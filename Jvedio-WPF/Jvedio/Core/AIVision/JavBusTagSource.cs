using Jvedio.Entity;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static Jvedio.App;

namespace Jvedio.Core.AIVision
{
    /// <summary>
    /// 原网站标签来源（JAVBus）：
    /// 1) SeedAll —— 一次性把种子 JSON 里的全部类别导入标签库（合并去重）。
    /// 2) FetchByVid —— 按影片编号抓视频页的「类别」名，供 AI 识别合并写入元数据类别。
    /// </summary>
    public static class JavBusTagSource
    {
        private const string BASE = "https://www.javbus.com";
        private static readonly CookieContainer CookieContainer = new CookieContainer();
        private static readonly HttpClient _http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler {
                UseCookies = true,
                CookieContainer = CookieContainer,
            };
            try {
                var proxy = ConfigManager.ProxyConfig?.GetWebProxy();
                if (proxy != null) {
                    handler.Proxy = proxy;
                    handler.UseProxy = true;
                }
            } catch (Exception ex) {
                Logger.Error($"JavBus proxy init failed: {ex.Message}");
            }
            var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.Add("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
            return http;
        }

        // 种子 JSON 随程序输出
        private static string SeedPath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Core", "AIVision", "JavBusGenres.json");

        public static bool SeedFileExists => File.Exists(SeedPath);

        /// <summary>
        /// 一次性把种子里的全部类别导入标签库。返回导入数量。
        /// 在后台执行，避免卡住 UI。
        /// </summary>
        public static Task<int> SeedAllAsync()
        {
            return Task.Run(() => {
                if (!SeedFileExists)
                    return 0;
                string json = File.ReadAllText(SeedPath);
                var list = JsonConvert.DeserializeObject<List<GenreItem>>(json);
                if (list == null)
                    return 0;
                var names = list.Select(x => x.name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
                var map = TagLibrary.EnsureTagsBulk(names);
                return map.Count;
            });
        }

        /// <summary>
        /// 按编号抓 JAVBus 视频页的「类别」名，返回规范化类别列表。
        /// vid 例：SSIS-001 / SSIS001。找不到返回空列表。
        /// </summary>
        public static async Task<List<string>> FetchByVidAsync(string vid)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(vid))
                return result;

            string clean = vid.Replace("-", "").ToUpper();
            string url = $"{BASE}/{clean}";
            try {
                string html = await GetHtmlAsync(url);

                result = ParseGenres(html)
                    .Select(TagAlias.Canonicalize)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            } catch (Exception ex) {
                Logger.Error($"JavBus fetch {url} failed: {ex.Message}");
            }
            return result;
        }

        /// <summary>
        /// 按编号/标题在 JAVBus 搜索，取第一个结果的类别（找不到返回空）。
        /// </summary>
        public static async Task<List<string>> SearchByKeywordAsync(string keyword)
        {
            if (string.IsNullOrWhiteSpace(keyword))
                return new List<string>();
            try {
                string html = await GetHtmlAsync($"{BASE}/search/{Uri.EscapeDataString(keyword.Trim())}");
                Match m = Regex.Match(html, "href=\"(/[A-Za-z0-9]{2,8}-\\d{2,5})\"");
                if (!m.Success)
                    return new List<string>();
                string page = await GetHtmlAsync(BASE + m.Groups[1].Value);
                return ParseGenres(page)
                    .Select(TagAlias.Canonicalize)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            } catch (Exception ex) {
                Logger.Error($"JavBus search {keyword} failed: {ex.Message}");
                return new List<string>();
            }
        }

        /// <summary>取页面；遇到年龄验证页则设 cookie 后重试一次。</summary>
        private static async Task<string> GetHtmlAsync(string url)
        {
            string html = await _http.GetStringAsync(url);
            if (html.Contains("Age Verification") || html.Contains("driver-verify")) {
                CookieContainer.SetCookies(new Uri(BASE), "existmag=mag");
                html = await _http.GetStringAsync(url);
            }
            return html;
        }

        /// <summary>
        /// 从 Jvedio 5.4 的旧数据库迁移「类别」：按 Path/VID 匹配当前库的视频，
        /// 把旧 metadata.Genre（\x07 分隔）归一化后写入新库的 metadata.Genre。
        /// 返回迁移的视频数。oldDbPath 例：E:\Jvedio-5.4\data\GODXQI\app_datas.sqlite
        /// </summary>
        public static int MigrateGenresFrom(string oldDbPath)
        {
            if (string.IsNullOrWhiteSpace(oldDbPath) || !File.Exists(oldDbPath))
                return 0;

            int migrated = 0;
            using (var conn = new System.Data.SQLite.SQLiteConnection($"Data Source={oldDbPath};Read Only=True;")) {
                conn.Open();
                using (var cmd = conn.CreateCommand()) {
                    cmd.CommandText =
                        "select m.DataID, m.Genre, v.VID from metadata m " +
                        "left join metadata_video v on v.DataID=m.DataID " +
                        "where m.Genre is not null and m.Genre!=''";
                    using (var reader = cmd.ExecuteReader()) {
                        while (reader.Read()) {
                            long oldId = reader.GetInt64(0);
                            string genre = reader.GetString(1);
                            string vid = reader.IsDBNull(2) ? null : reader.GetString(2);

                            // 找新库里对应的视频：先按 VID，再按路径
                            long? newId = null;
                            if (!string.IsNullOrEmpty(vid)) {
                                var byVid = MapperManager.metaDataMapper.Select(
                                    $"select m.DataID from metadata m join metadata_video v on v.DataID=m.DataID " +
                                    $"where v.VID='{vid.Replace("'", "''")}' and m.DBId={ConfigManager.Main.CurrentDBId} limit 1");
                                if (byVid != null && byVid.Count > 0 && byVid[0].ContainsKey("DataID"))
                                    newId = Convert.ToInt64(byVid[0]["DataID"]);
                            }
                            if (newId == null) {
                                var byPath = MapperManager.metaDataMapper.Select(
                                    $"select DataID from metadata where DBId={ConfigManager.Main.CurrentDBId} " +
                                    $"and Path in (select Path from metadata where DataID={oldId}) limit 1");
                                if (byPath != null && byPath.Count > 0 && byPath[0].ContainsKey("DataID"))
                                    newId = Convert.ToInt64(byPath[0]["DataID"]);
                            }
                            if (newId == null)
                                continue;

                            var cats = genre.Split(SuperUtils.Values.ConstValues.Separator)
                                .Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                            TagLibrary.EnsureGenres(newId.Value, cats);
                            migrated++;
                        }
                    }
                }
            }
            return migrated;
        }

        /// <summary>
        /// 从视频页 HTML 解析「类别」区块的标签名。
        /// JAVBus 视频页类别形如 &lt;a href="/genre/xx"&gt;名称&lt;/a&gt;。
        /// </summary>
        private static List<string> ParseGenres(string html)
        {
            var tags = new List<string>();
            if (string.IsNullOrEmpty(html))
                return tags;
            var matches = Regex.Matches(html, "/genre/([a-z0-9]+)\"[^>]*>([^<]+)<",
                RegexOptions.IgnoreCase);
            foreach (Match m in matches) {
                string name = TagAlias.Canonicalize(m.Groups[2].Value.Trim());
                // 排除导航栏的固定项
                if (name == "高清" || name == "字幕" || name == "有码" || name == "无码")
                    continue;
                if (!string.IsNullOrEmpty(name))
                    tags.Add(name);
            }
            return tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private class GenreItem
        {
            public string id { get; set; }
            public string name { get; set; }
        }
    }
}