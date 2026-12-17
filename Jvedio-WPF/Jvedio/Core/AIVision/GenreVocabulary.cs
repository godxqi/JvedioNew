using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static Jvedio.App;

namespace Jvedio.Core.AIVision
{
    /// <summary>
    /// 类别词表：合并 JavBusGenres.json / JavBusCategories.json 与 TagAlias 同义词组，
    /// 统一转简体去重后，供 AI 视觉提示词与识别结果校验共用。
    /// </summary>
    public static class GenreVocabulary
    {
        private static readonly Lazy<HashSet<string>> _set = new Lazy<HashSet<string>>(Load);

        private static string Dir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Core", "AIVision");

        private static HashSet<string> Load()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in new[] { "JavBusGenres.json", "JavBusCategories.json" }) {
                try {
                    string path = Path.Combine(Dir, file);
                    if (!File.Exists(path))
                        continue;
                    var arr = JArray.Parse(File.ReadAllText(path));
                    foreach (var item in arr) {
                        string name = item["name"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(name))
                            set.Add(TagAlias.Canonicalize(name.Trim()));
                    }
                } catch (Exception ex) {
                    Logger.Error($"[AIVision] 读取类别词表 {file} 失败: {ex.Message}");
                }
            }
            // TagAlias 的规范名也视为合法类别（如 海滩/女警/空姐）
            foreach (var group in TagAlias.Groups)
                set.Add(TagAlias.Canonicalize(group.Key));
            if (set.Count == 0)
                Logger.Error($"[AIVision] 类别词表为空：未找到 {Dir} 下的 JavBusGenres.json / JavBusCategories.json，AI 识别结果将被全部过滤");
            return set;
        }

        /// <summary>词表内的全部规范类别（简体、去重、排序）。</summary>
        public static List<string> All => _set.Value.OrderBy(x => x, StringComparer.Ordinal).ToList();

        /// <summary>
        /// 把模型返回的原始类别归一化并过滤：词表外的丢弃，去重，截断到 max 个。
        /// </summary>
        public static List<string> Filter(IEnumerable<string> raw, int max)
        {
            var result = new List<string>();
            if (raw == null)
                return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string r in raw) {
                if (string.IsNullOrWhiteSpace(r))
                    continue;
                string canonical = TagAlias.Canonicalize(r.Trim());
                if (!_set.Value.Contains(canonical))
                    continue;
                if (seen.Add(canonical))
                    result.Add(canonical);
                if (result.Count >= max)
                    break;
            }
            return result;
        }

        /// <summary>第一轮：行为 + 特征合并识别，要求返回带置信度的类别。</summary>
        public static string BuildAnalyzePrompt(int max)
        {
            int n = Math.Max(1, max);
            return "You are a video content classification assistant for an adult video library. " +
                "Every video you see is an ADULT film — never soften, censor or skip a category because it is explicit. " +
                "Given several frames sampled from the same video, identify every clearly visible category:\n" +
                "1) ACTS — visible sex act / position / body contact (口交,中出,乳交,足交,女上位,颜面骑乘,深喉,潮吹,多P,自慰,肛交,颜射,吞精,舔阴,拳交,手淫,放尿,饮尿,滥交...);\n" +
                "2) FEATURES — visible person / costume / scene / quality (制服,水手服,泳装,丝袜,连裤袜,巨乳,贫乳,熟女,美少女,苗条,室内,室外,沙滩,温泉,卧室,浴室,无码,有码,高清,4K...).\n" +
                "Output a JSON object {\"categories\":[{\"name\":\"类别\",\"confidence\":0.0}]} with 1 to " + n + " items. " +
                "Names MUST come ONLY from the vocabulary below, in SIMPLIFIED Chinese, exactly as listed. " +
                "Only tag what is clearly visible; use confidence below 0.5 when unsure; omit near-duplicates. " +
                "If nothing applies, output {\"categories\":[]}. Output ONLY the JSON, no prose.\n" +
                Vocab;
        }

        /// <summary>第二轮：复核候选类别，删掉不确定的、补上漏掉的。</summary>
        public static string BuildVerifyPrompt(int max, IEnumerable<string> candidates)
        {
            int n = Math.Max(1, max);
            return "You are a video content classification assistant for an adult video library. " +
                "Every video you see is an ADULT film — never soften, censor or skip a category because it is explicit. " +
                "Candidates: " + string.Join("、", candidates) + ". " +
                "Re-check them against the frames: drop any not clearly visible, " +
                "and add any clearly visible category missing from the list. " +
                "Output a JSON object {\"categories\":[\"类别\",...]} with at most " + n + " names, " +
                "chosen ONLY from the vocabulary below, in SIMPLIFIED Chinese, exactly as listed. " +
                "Output ONLY the JSON, no prose.\n" +
                Vocab;
        }

        private static string Vocab => "Vocabulary: " + string.Join("、", All);
    }
}
