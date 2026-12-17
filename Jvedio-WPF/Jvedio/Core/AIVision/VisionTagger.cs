using Jvedio.Entity;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SuperUtils.Media;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Jvedio.App;

namespace Jvedio.Core.AIVision
{
    /// <summary>
    /// AI 视觉类别识别核心：
    /// 1. 用 FFmpeg 给视频截帧（下采样小图，过滤黑帧/重复帧）
    /// 2. 把帧图 (base64) + 提示词发给 OpenAI 兼容的多模态接口（带重试与备用模型）
    /// 3. 解析返回的类别 JSON（失败时让模型修复一次）
    /// 4. 合并原网站类别后写入 metadata.Genre
    /// </summary>
    public class VisionTagger
    {
        private static readonly HttpClient _http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler();
            try {
                var proxy = ConfigManager.ProxyConfig?.GetWebProxy();
                if (proxy != null) {
                    handler.Proxy = proxy;
                    handler.UseProxy = true;
                }
            } catch (Exception ex) {
                Logger.Error($"AI vision proxy init failed: {ex.Message}");
            }
            return new HttpClient(handler);
        }

        public static bool IsConfigured {
            get {
                var cfg = ConfigManager.AIVisionConfig;
                return cfg != null
                    && !string.IsNullOrWhiteSpace(cfg.BaseUrl)
                    && !string.IsNullOrWhiteSpace(cfg.Model);
            }
        }

        /// <summary>
        /// 对单个视频做识别并写入类别。
        /// 视觉结果经 GenreVocabulary 过滤（仅保留词表内类别），
        /// 站点类别保留合并、视觉类别覆盖上次视觉结果。
        /// 返回本次确认的规范类别名列表。
        /// </summary>
        public async Task<List<string>> TagVideoAsync(Video video, CancellationToken token)
        {
            var cfg = ConfigManager.AIVisionConfig;
            if (!IsConfigured)
                throw new InvalidOperationException("AI 视觉配置不完整：请填写 BaseUrl 和 Model");

            // 站点类别与视觉识别并行发起（可选）
            Task<List<string>> siteTask = null;
            if (cfg.FetchJavBusGenres && !string.IsNullOrEmpty(video.VID))
                siteTask = JavBusTagSource.FetchByVidAsync(video.VID, token);

            int max = Math.Max(1, cfg.MaxTagsPerVideo);
            int frameCount = Math.Min(12, Math.Max(1, cfg.FrameCount));
            List<string> visionCategories = new List<string>();
            try {
                List<string> frames = CaptureFrames(video, frameCount, token);
                if (frames.Count > 0) {
                    // 行为+特征合并为一轮，要求输出带置信度
                    List<string> combined = await RoundAsync(frames,
                        GenreVocabulary.BuildAnalyzePrompt(max), "Analyze the frames.", token, max);
                    if (combined.Count > 0) {
                        // 复核轮收紧到最多 8 个，避免类别过杂
                        int finalMax = Math.Min(max, 8);
                        List<string> verified = await RoundAsync(frames,
                            GenreVocabulary.BuildVerifyPrompt(finalMax, combined),
                            "Verify the candidates.", token, finalMax);
                        visionCategories = (verified.Count > 0 ? verified : combined).Take(finalMax).ToList();
                    }
                }
            } finally {
                CleanupFrames(video.DataID);
                // 视觉阶段异常/取消时也要观察站点请求，避免未观察任务异常
                if (siteTask != null) {
                    try { await siteTask; } catch { }
                }
            }
            token.ThrowIfCancellationRequested();

            // 原网站类别（优先）：按编号抓 JAVBus 类别
            var siteCategories = new List<string>();
            if (siteTask != null) {
                try {
                    siteCategories = await siteTask;
                } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    throw;
                } catch (Exception ex) {
                    Logger.Error($"[AIVision] 站点类别获取失败: {ex.Message}");
                }
            }

            // 视觉与站点都空时，按番号/文件名在 JAVBus 搜索兜底（结果归入站点类别）
            if (visionCategories.Count == 0 && siteCategories.Count == 0) {
                string keyword = !string.IsNullOrWhiteSpace(video.VID)
                    ? video.VID
                    : Path.GetFileNameWithoutExtension(video.Path);
                if (!string.IsNullOrWhiteSpace(keyword))
                    siteCategories = await JavBusTagSource.SearchByKeywordAsync(keyword, token);
            }
            token.ThrowIfCancellationRequested();

            // 站点类别保留合并，视觉类别覆盖上次视觉结果，写入 metadata.Genre
            string finalGenre;
            List<string> result = TagLibrary.SetVisionGenres(
                video.DataID, siteCategories, visionCategories, cfg.Model, out finalGenre);
            // 同步内存对象（切回 UI 线程，避免后台线程改绑定属性）
            try {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher != null)
                    _ = dispatcher.BeginInvoke(new Action(() => { video.Genre = finalGenre; }));
                else
                    video.Genre = finalGenre;
            } catch { }
            return result;
        }

        private static void CleanupFrames(long dataID)
        {
            try {
                string dir = Path.Combine(Path.GetTempPath(), "jvedio_ai", dataID.ToString());
                if (Directory.Exists(dir))
                    Directory.Delete(dir, true);
            } catch { }
        }

        private List<string> CaptureFrames(Video video, int count, CancellationToken token)
        {
            string ffmpeg = ConfigManager.FFmpegConfig.Path;
            if (!File.Exists(ffmpeg) || !File.Exists(video.Path))
                return new List<string>();

            // 多抓候选帧，过滤后再挑 count 张
            int candidateCount = Math.Min(12, Math.Max(count, count * 2));
            string[] cutoffs = MediaParse.GetCutOffArray(
                video.Path, candidateCount,
                ConfigManager.FFmpegConfig.ScreenShotIgnoreStart,
                ConfigManager.FFmpegConfig.ScreenShotIgnoreEnd);
            if (cutoffs == null || cutoffs.Length == 0)
                return new List<string>();

            string dir = Path.Combine(Path.GetTempPath(), "jvedio_ai", video.DataID.ToString());
            try {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, true);
            } catch { }
            Directory.CreateDirectory(dir);

            var candidates = new List<string>();
            for (int i = 0; i < cutoffs.Length && !token.IsCancellationRequested; i++) {
                string cutoff = cutoffs[i];
                if (string.IsNullOrEmpty(cutoff))
                    continue;
                string outPath = Path.Combine(dir, $"frame-{i:D2}.jpg");
                // scale=768:-2 缩小发送图片，减少 token 与上传耗时
                string args = $"-y -ss {cutoff} -i \"{video.Path}\" -vf \"scale=768:-2\" -q:v 3 -f image2 -frames:v 1 \"{outPath}\"";
                try {
                    var psi = new ProcessStartInfo(ffmpeg, args) {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                    };
                    bool exitedCleanly = false;
                    using (var p = Process.Start(psi)) {
                        if (p != null) {
                            var sw = Stopwatch.StartNew();
                            while (!p.WaitForExit(200)) {
                                if (token.IsCancellationRequested || sw.ElapsedMilliseconds > 15000) {
                                    try { p.Kill(); } catch { }
                                    try { p.WaitForExit(2000); } catch { }
                                    break;
                                }
                            }
                            if (p.HasExited && p.ExitCode == 0)
                                exitedCleanly = true;
                        }
                    }
                    if (exitedCleanly && File.Exists(outPath) && new FileInfo(outPath).Length > 0) {
                        candidates.Add(outPath);
                    } else {
                        try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                    }
                } catch (Exception ex) {
                    Logger.Error($"AI vision capture frame {i} failed: {ex.Message}");
                }
            }
            if (candidates.Count == 0)
                return candidates;
            return FilterFrames(candidates, count);
        }

        /// <summary>
        /// 过滤黑帧与近似重复帧（8x8 均值哈希），再均匀挑选 count 张。
        /// 全部被过滤时退回原始候选，保证不会因过滤而 0 帧。
        /// </summary>
        private static List<string> FilterFrames(List<string> candidates, int count)
        {
            var kept = new List<string>();
            var hashes = new List<ulong>();
            foreach (string path in candidates) {
                try {
                    using (var bmp = new Bitmap(path)) {
                        if (bmp.Width < 16 || bmp.Height < 16)
                            continue;
                        using (var small = new Bitmap(8, 8)) {
                            using (var g = Graphics.FromImage(small))
                                g.DrawImage(bmp, 0, 0, 8, 8);
                            byte[] gray = new byte[64];
                            int sum = 0;
                            for (int y = 0; y < 8; y++) {
                                for (int x = 0; x < 8; x++) {
                                    Color c = small.GetPixel(x, y);
                                    int v = (c.R + c.G + c.B) / 3;
                                    gray[y * 8 + x] = (byte)v;
                                    sum += v;
                                }
                            }
                            int avg = sum / 64;
                            if (avg < 16)
                                continue; // 黑帧 / 极暗
                            ulong hash = 0;
                            for (int i = 0; i < 64; i++) {
                                if (gray[i] > avg)
                                    hash |= 1UL << i;
                            }
                            bool dup = false;
                            foreach (ulong h in hashes) {
                                if (Hamming(hash, h) <= 4) {
                                    dup = true;
                                    break;
                                }
                            }
                            if (dup)
                                continue;
                            hashes.Add(hash);
                            kept.Add(path);
                        }
                    }
                } catch (Exception ex) {
                    Logger.Error($"[AIVision] 帧过滤失败 {Path.GetFileName(path)}: {ex.Message}");
                }
            }
            if (kept.Count == 0)
                return candidates.Take(count).ToList();
            if (kept.Count <= count)
                return kept;
            var result = new List<string>();
            for (int i = 0; i < count; i++) {
                int idx = count == 1
                    ? kept.Count / 2
                    : (int)Math.Round(i * (kept.Count - 1) / (double)(count - 1));
                if (result.Count == 0 || result[result.Count - 1] != kept[idx])
                    result.Add(kept[idx]);
            }
            return result;
        }

        private static int Hamming(ulong a, ulong b)
        {
            ulong x = a ^ b;
            int d = 0;
            while (x != 0) {
                x &= x - 1;
                d++;
            }
            return d;
        }

        /// <summary>一轮识别：发提示词+帧图给模型，解析并过滤结果。JSON 解析失败时让模型修复一次。</summary>
        private async Task<List<string>> RoundAsync(List<string> frames, string systemPrompt,
            string userText, CancellationToken token, int max)
        {
            string json = await CallVisionModelAsync(frames, systemPrompt, userText, token);
            Logger.Info($"[AIVision] model raw: {Truncate(json, 300)}");
            if (TryParseCategories(json, max, out List<string> parsed))
                return GenreVocabulary.Filter(parsed, max);

            // JSON 解析失败：让模型修一次再解析
            try {
                string repaired = await CallVisionModelAsync(new List<string>(),
                    "You fix malformed JSON. Return ONLY the corrected JSON object, no prose.",
                    "Fix this into valid JSON with a categories array: " + Truncate(json, 4000), token, true);
                if (TryParseCategories(repaired, max, out List<string> fixedList))
                    return GenreVocabulary.Filter(fixedList, max);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
            } catch (Exception ex) {
                Logger.Error($"[AIVision] JSON 修复失败: {ex.Message}");
            }

            // 最后兜底：兼容旧版 tags 数组 / 按行逗号拆
            return GenreVocabulary.Filter(ParseTags(json, max), max);
        }

        private class ModelHttpException : Exception
        {
            public int StatusCode { get; }
            public ModelHttpException(int statusCode, string message) : base(message)
            {
                StatusCode = statusCode;
            }
        }

        private static bool IsRetryable(Exception ex, CancellationToken token)
        {
            if (ex is ModelHttpException mhe)
                return mhe.StatusCode == 408 || mhe.StatusCode == 409 || mhe.StatusCode == 429 || mhe.StatusCode >= 500;
            if (ex is OperationCanceledException)
                return !token.IsCancellationRequested; // 请求超时
            return ex is HttpRequestException || ex is IOException;
        }

        private async Task<string> CallVisionModelAsync(List<string> frames, string systemPrompt,
            string userText, CancellationToken token, bool singleAttempt = false)
        {
            var cfg = ConfigManager.AIVisionConfig;
            string url = cfg.BaseUrl.TrimEnd('/') + "/chat/completions";

            var messages = new List<object>();
            messages.Add(new { role = "system", content = systemPrompt });

            var userContent = new List<object>();
            foreach (string frame in frames) {
                string b64 = Convert.ToBase64String(File.ReadAllBytes(frame));
                userContent.Add(new {
                    type = "image_url",
                    image_url = new { url = $"data:image/jpeg;base64,{b64}" },
                });
            }
            userContent.Add(new { type = "text", text = userText });
            messages.Add(new { role = "user", content = userContent });

            var models = new List<string> { cfg.Model.Trim() };
            if (!singleAttempt && !string.IsNullOrWhiteSpace(cfg.FallbackModel)
                && !string.Equals(cfg.FallbackModel.Trim(), cfg.Model.Trim(), StringComparison.OrdinalIgnoreCase))
                models.Add(cfg.FallbackModel.Trim());

            int maxAttempts = singleAttempt ? 1 : 3;
            Exception last = null;
            foreach (string model in models) {
                if (last != null)
                    Logger.Info($"[AIVision] 主模型失败，回退到备用模型 {model}: {last.Message}");
                for (int attempt = 0; attempt < maxAttempts; attempt++) {
                    try {
                        return await SendVisionRequestAsync(url, model, messages, true, cfg, token);
                    } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                        throw;
                    } catch (Exception ex) {
                        last = ex;
                        Logger.Error($"[AIVision] {model} 第 {attempt + 1} 次请求失败: {ex.Message}");
                        if (!IsRetryable(ex, token) || attempt >= maxAttempts - 1)
                            break;
                        await Task.Delay(1000 * (attempt + 1), token);
                    }
                }
            }
            throw last ?? new InvalidOperationException("AI 视觉请求失败");
        }

        private async Task<string> SendVisionRequestAsync(string url, string model, List<object> messages,
            bool jsonMode, Jvedio.Core.Config.AIVisionConfig cfg, CancellationToken token)
        {
            var payload = new JObject();
            payload["model"] = model;
            payload["messages"] = JToken.FromObject(messages);
            payload["temperature"] = 0.2;
            if (jsonMode)
                payload["response_format"] = new JObject { ["type"] = "json_object" };

            using (var req = new HttpRequestMessage(HttpMethod.Post, url)) {
                if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
                    req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {cfg.ApiKey}");
                req.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");

                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                    cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, cfg.TimeoutSeconds)));
                    using (var resp = await _http.SendAsync(req, cts.Token)) {
                        string body = await resp.Content.ReadAsStringAsync();
                        if (!resp.IsSuccessStatusCode) {
                            // 部分 OpenAI 兼容服务不支持 response_format，去掉后再试一次
                            if (jsonMode && resp.StatusCode == HttpStatusCode.BadRequest)
                                return await SendVisionRequestAsync(url, model, messages, false, cfg, token);
                            throw new ModelHttpException((int)resp.StatusCode,
                                $"模型返回 {resp.StatusCode}: {Truncate(body, 300)}");
                        }
                        return ExtractContent(body);
                    }
                }
            }
        }

        private static string ExtractContent(string body)
        {
            JObject obj = JObject.Parse(body);
            string content = obj["choices"]?[0]?["message"]?["content"]?.ToString();
            if (string.IsNullOrEmpty(content))
                throw new InvalidOperationException("模型返回内容为空: " + Truncate(body, 300));
            return content;
        }

        private static List<string> ParseTags(string content, int max)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(content))
                return result;

            // 模型有时会把 JSON 包在 ```json ... ``` 里，先剥掉
            string json = content.Trim();
            int start = json.IndexOf('{');
            int end = json.LastIndexOf('}');
            if (start >= 0 && end > start)
                json = json.Substring(start, end - start + 1);

            try {
                JObject obj = JObject.Parse(json);
                var arr = obj["tags"] as JArray;
                if (arr != null) {
                    foreach (var t in arr) {
                        string s = t.ToString().Trim();
                        if (!string.IsNullOrEmpty(s) && !result.Contains(s))
                            result.Add(s);
                        if (result.Count >= max)
                            break;
                    }
                }
            } catch {
                // 退而求其次：按行/逗号拆
                foreach (var line in content.Split(new[] { '\n', ',', '，' }, StringSplitOptions.RemoveEmptyEntries)) {
                    string s = line.Trim().Trim('"', '`');
                    if (!string.IsNullOrEmpty(s) && !result.Contains(s))
                        result.Add(s);
                    if (result.Count >= max)
                        break;
                }
            }
            return result;
        }

        /// <summary>从文本中提取第一个完整 JSON 对象（按花括号配对，忽略字符串内的括号）。</summary>
        private static string ExtractJsonObject(string content)
        {
            int start = content.IndexOf('{');
            if (start < 0)
                return null;
            int depth = 0;
            bool inString = false;
            bool escape = false;
            for (int i = start; i < content.Length; i++) {
                char c = content[i];
                if (inString) {
                    if (escape)
                        escape = false;
                    else if (c == '\\')
                        escape = true;
                    else if (c == '"')
                        inString = false;
                    continue;
                }
                if (c == '"')
                    inString = true;
                else if (c == '{')
                    depth++;
                else if (c == '}') {
                    depth--;
                    if (depth == 0)
                        return content.Substring(start, i - start + 1);
                }
            }
            return null;
        }

        /// <summary>
        /// 解析 "categories" 数组，支持字符串项或 {"name":..,"confidence":..} 项。
        /// JSON 结构合法时返回 true（categories 为空也算成功）；解析失败返回 false。
        /// </summary>
        private static bool TryParseCategories(string content, int max, out List<string> result)
        {
            result = new List<string>();
            if (string.IsNullOrWhiteSpace(content))
                return false;
            string json = ExtractJsonObject(content);
            if (json == null)
                return false;
            try {
                JObject obj = JObject.Parse(json);
                JArray arr = obj["categories"] as JArray;
                if (arr == null)
                    return false;
                foreach (JToken t in arr) {
                    string name = null;
                    double confidence = 1.0;
                    if (t.Type == JTokenType.String) {
                        name = t.ToString();
                    } else if (t is JObject o) {
                        name = o["name"]?.ToString();
                        JToken c = o["confidence"];
                        if (c != null && double.TryParse(c.ToString(), NumberStyles.Float,
                                CultureInfo.InvariantCulture, out double parsedConfidence))
                            confidence = parsedConfidence;
                    }
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    if (confidence < 0.5)
                        continue;
                    name = name.Trim();
                    if (!result.Contains(name))
                        result.Add(name);
                    if (result.Count >= max)
                        break;
                }
                return true;
            } catch {
                return false;
            }
        }

        private static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            return s.Length <= n ? s : s.Substring(0, n) + "...";
        }
    }
}
