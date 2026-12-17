using Jvedio.Entity;
using Jvedio.Entity.CommonSQL;
using Jvedio.Mapper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SuperUtils.Media;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Jvedio.App;

namespace Jvedio.Core.AIVision
{
    /// <summary>
    /// AI 视觉类别识别核心：
    /// 1. 用 FFmpeg 给视频截帧
    /// 2. 把帧图 (base64) + 提示词发给 OpenAI 兼容的多模态接口
    /// 3. 解析返回的类别 JSON
    /// 4. 合并原网站类别后写入 metadata.Genre
    /// </summary>
    public class VisonTagger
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

        /// <summary>
        /// 对单个视频做识别并写入类别。
        /// 视觉结果经 GenreVocabulary 过滤（仅保留词表内类别），
        /// 站点类别保留合并、视觉类别覆盖上次视觉结果。
        /// 返回本次确认的规范类别名列表。
        /// </summary>
        public async Task<List<string>> TagVideoAsync(Video video, CancellationToken token)
        {
            var cfg = ConfigManager.AIVisionConfig;
            if (string.IsNullOrWhiteSpace(cfg.BaseUrl) || string.IsNullOrWhiteSpace(cfg.Model))
                throw new InvalidOperationException("AI 视觉配置不完整：请填写 BaseUrl 和 Model");

            // 1. 视觉识别：行为轮 → 特征轮 → 复核轮，全空时去 JAVBus 搜标题兜底
            int max = Math.Max(1, cfg.MaxTagsPerVideo);
            List<string> visionCategories = new List<string>();
            try {
                List<string> frames = CaptureFrames(video, Math.Max(1, cfg.FrameCount), token);
                if (frames.Count > 0) {
                    List<string> acts = await RoundAsync(frames,
                        GenreVocabulary.BuildBehaviorPrompt(max), "List the visible acts.", token, max);
                    List<string> features = await RoundAsync(frames,
                        GenreVocabulary.BuildFeaturePrompt(max), "List the visible features.", token, max);
                    var combined = acts.Concat(features).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    // 复核轮收紧到最多 8 个，避免类别过杂
                    int finalMax = Math.Min(max, 8);
                    List<string> verified = await RoundAsync(frames,
                        GenreVocabulary.BuildVerifyPrompt(finalMax, combined), "Verify the candidates.", token, finalMax);
                    visionCategories = (verified.Count > 0 ? verified : combined).Take(finalMax).ToList();
                    if (visionCategories.Count == 0)
                        visionCategories = await SearchFallbackAsync(video);
                }
            } finally {
                CleanupFrames(video.DataID);
            }
            token.ThrowIfCancellationRequested();

            // 2. 原网站类别（优先）：按编号抓 JAVBus 类别
            var siteCategories = new List<string>();
            if (!string.IsNullOrEmpty(video.VID)) {
                siteCategories = await JavBusTagSource.FetchByVidAsync(video.VID);
            }
            token.ThrowIfCancellationRequested();

            // 3. 站点类别保留合并，视觉类别覆盖上次视觉结果，写入 metadata.Genre
            return TagLibrary.SetVisionGenres(video.DataID, siteCategories, visionCategories);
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

            string[] cutoffs = MediaParse.GetCutOffArray(
                video.Path, count,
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

            var result = new List<string>();
            for (int i = 0; i < cutoffs.Length && !token.IsCancellationRequested; i++) {
                string cutoff = cutoffs[i];
                if (string.IsNullOrEmpty(cutoff))
                    continue;
                string outPath = Path.Combine(dir, $"frame-{i:D2}.jpg");
                string args = $"-y -ss {cutoff} -i \"{video.Path}\" -f image2 -frames:v 1 \"{outPath}\"";
                try {
                    var psi = new ProcessStartInfo(ffmpeg, args) {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                    };
                    using (var p = Process.Start(psi)) {
                        if (p != null && !p.WaitForExit(15000)) {
                            try { p.Kill(); } catch { }
                        }
                    }
                    if (File.Exists(outPath))
                        result.Add(outPath);
                } catch (Exception ex) {
                    Logger.Error($"AI vision capture frame {i} failed: {ex.Message}");
                }
            }
            return result;
        }

        /// <summary>一轮识别：发提示词+帧图给模型，解析并过滤结果。</summary>
        private async Task<List<string>> RoundAsync(List<string> frames, string systemPrompt,
            string userText, CancellationToken token, int max)
        {
            string json = await CallVisionModelAsync(frames, systemPrompt, userText, token);
            Logger.Info($"[AIVision] model raw: {Truncate(json, 300)}");
            var parsed = GenreVocabulary.Filter(ParseCategories(json, max), max);
            if (parsed.Count == 0)
                parsed = GenreVocabulary.Filter(ParseTags(json, max), max); // 兼容旧格式
            return parsed;
        }

        /// <summary>视觉识别全空时，按番号/文件名在 JAVBus 搜类别兜底。</summary>
        private async Task<List<string>> SearchFallbackAsync(Video video)
        {
            string keyword = !string.IsNullOrWhiteSpace(video.VID)
                ? video.VID
                : Path.GetFileNameWithoutExtension(video.Path);
            if (string.IsNullOrWhiteSpace(keyword))
                return new List<string>();
            return await JavBusTagSource.SearchByKeywordAsync(keyword);
        }

        private async Task<string> CallVisionModelAsync(List<string> frames, string systemPrompt,
            string userText, CancellationToken token)
        {
            var cfg = ConfigManager.AIVisionConfig;
            string url = cfg.BaseUrl.TrimEnd('/') + "/chat/completions";

            var content = new List<object>();
            content.Add(new { role = "system", content = systemPrompt });

            var userContent = new List<object>();
            foreach (string frame in frames) {
                string b64 = Convert.ToBase64String(File.ReadAllBytes(frame));
                userContent.Add(new {
                    type = "image_url",
                    image_url = new { url = $"data:image/jpeg;base64,{b64}" },
                });
            }
            userContent.Add(new { type = "text", text = userText });
            content.Add(new { role = "user", content = userContent });

            var payload = new {
                model = cfg.Model,
                messages = content,
                temperature = 0.2,
            };

            using (var req = new HttpRequestMessage(HttpMethod.Post, url)) {
                if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
                    req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {cfg.ApiKey}");
                req.Content = new StringContent(
                    JsonConvert.SerializeObject(payload),
                    Encoding.UTF8, "application/json");

                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                    cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, cfg.TimeoutSeconds)));
                    using (var resp = await _http.SendAsync(req, cts.Token)) {
                        string body = await resp.Content.ReadAsStringAsync();
                        if (!resp.IsSuccessStatusCode)
                            throw new InvalidOperationException($"模型返回 {resp.StatusCode}: {Truncate(body, 300)}");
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

        /// <summary>
        /// 从模型返回 JSON 中解析 "categories" 数组（类别）。解析失败返回空列表。
        /// </summary>
        private static List<string> ParseCategories(string content, int max)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(content))
                return result;
            string json = content.Trim();
            int start = json.IndexOf('{');
            int end = json.LastIndexOf('}');
            if (start >= 0 && end > start)
                json = json.Substring(start, end - start + 1);
            try {
                JObject obj = JObject.Parse(json);
                var arr = obj["categories"] as JArray;
                if (arr != null) {
                    foreach (var t in arr) {
                        string s = t.ToString().Trim();
                        if (!string.IsNullOrEmpty(s) && !result.Contains(s))
                            result.Add(s);
                        if (result.Count >= max)
                            break;
                    }
                }
            } catch { }
            return result;
        }

        private static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            return s.Length <= n ? s : s.Substring(0, n) + "...";
        }
    }
}