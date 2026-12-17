using System;
using System.Collections.Generic;
using System.Linq;

namespace Jvedio.Core.AIVision
{
    /// <summary>
    /// 标签同义词归一化：把中英文/近义词标签映射到同一个规范名（canonical）。
    /// 用于把原网站标签与视觉识别标签合并到同一 TagID。
    /// 规则：先查静态映射表；查不到则视为自身规范名（后续可扩展 AI 兜底）。
    /// </summary>
    public static class TagAlias
    {
        // 规范名 => 同义词集合（含规范名本身）
        private static readonly Dictionary<string, HashSet<string>> _groups =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        // 同义词 => 规范名 的快速索引
        private static readonly Dictionary<string, string> _toCanonical =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 常见繁体字 => 简体字，用于把 JAVBus 等来源的标签统一成简体
        private const string TraditionalChars = "並亂亞來侶倫側傭傳僅儀優兒內兩別劇動務區呂員喪單嘔圍執場塊姦婦嬌嬪學宮實寫對導師幫庫廚強後徑從恥惡愛態應懷戀戰戲戶掃掛擊據擾攝數時曬書會條業槍標樣橫檢欄歸氣湯準溫漁濫濾灘為無燒狀獵現畫異當瘋癡發監碼禮種稱窺競範籤紀紙細紹組結絲綁經綜網緊編緩縛總職腳腸膚臉與舊莖著蕩薦藝藥蘿處號蠻裝裡製複褲褻襪規視親覺觀觸設試詳誌語調講謝證識護變讓豔貓貧質賽車軌軍輕輪辦這連進運過遷選邊醫錄鏡長門開間闆陰陽雙雜電頁項頸頻題顏類顯風飲餘馬騎騷驗體鬥點齡";
        private const string SimplifiedChars = "并乱亚来侣伦侧佣传仅仪优儿内两别剧动务区吕员丧单呕围执场块奸妇娇嫔学宫实写对导师帮库厨强后径从耻恶爱态应怀恋战戏户扫挂击据扰摄数时晒书会条业枪标样横检栏归气汤准温渔滥滤滩为无烧状猎现画异当疯痴发监码礼种称窥竞范签纪纸细绍组结丝绑经综网紧编缓缚总职脚肠肤脸与旧茎着荡荐艺药萝处号蛮装里制复裤亵袜规视亲觉观触设试详志语调讲谢证识护变让艳猫贫质赛车轨军轻轮办这连进运过迁选边医录镜长门开间板阴阳双杂电页项颈频题颜类显风饮余马骑骚验体斗点龄";
        private static readonly Dictionary<char, char> _t2s = new Dictionary<char, char>();

        static TagAlias()
        {
            if (TraditionalChars.Length != SimplifiedChars.Length)
                throw new InvalidOperationException("繁简字映射长度不一致");
            for (int i = 0; i < TraditionalChars.Length; i++)
                _t2s[TraditionalChars[i]] = SimplifiedChars[i];

            // 服装 / 制服
            Add("丝袜", "丝袜", "丝袜", "stockings", "pantyhose", "tights", "黑丝", "white stockings", "白丝");
            Add("制服", "制服", "uniform", "school uniform", "学生服", "seifuku");
            Add("水手服", "水手服", "sailor", "sailor uniform", "セーラー服");
            Add("护士", "护士", "护士", "nurse", "ナース");
            Add("女警", "女警", "police", "cop", "警官");
            Add("空姐", "空姐", "flight attendant", "stewardess", "キャビンアテンダント");
            Add("旗袍", "旗袍", "cheongsam", "qipao");
            Add("和服", "和服", "kimono", "着物");
            Add("泳装", "泳装", "泳装", "swimsuit", "swimwear", "bikini", "比基尼", "水着");
            Add("死库水", "死库水", "school swimsuit", "競泳水着");
            Add("内衣", "内衣", "内衣", "lingerie", "underwear", "pants", "下着", "パンティ");
            Add("外套", "外套", "coat", "jacket");
            Add("西装", "西装", "suit", "背広");

            // 场景
            Add("室内", "室内", "indoor", "屋内");
            Add("室外", "室外", "outdoor", "屋外");
            Add("海滩", "海滩", "beach", "砂浜", "海");
            Add("办公室", "办公室", "office", "オフィス");
            Add("教室", "教室", "classroom", "教室");
            Add("浴室", "浴室", "bathroom", "風呂", "お風呂");
            Add("厨房", "厨房", "kitchen", "台所");
            Add("卧室", "卧室", "bedroom", "寝室");
            Add("酒店", "酒店", "hotel", "ホテル");
            Add("温泉", "温泉", "hot spring", "onsen", "汤");

            // 动作 / 姿态
            Add("站立", "站立", "standing", "立ち");
            Add("跪跪", "跪跪", "kneeling", "跪く");
            Add("躺着", "躺着", "lying", "横たわる");
            Add("趴着", "趴着", "prone", "うつ伏せ");
            Add("舞蹈", "舞蹈", "dance", "ダンス");
            Add("自拍", "自拍", "selfie", "自撮り");

            // 人数 / 类型
            Add("单人", "单人", "solo", "単体", "1人");
            Add("双人", "双人", "duo", "2人", "double");
            Add("三人", "三人", "trio", "3人");
            Add("多人", "多人", "group", "複数");

            // 身体特征
            Add("大码", "大码", "plus size", "巨乳", "豊乳");
            Add("苗条", "苗条", "slim", "細身");
            Add("金发", "金发", "blonde", "金髪");
            Add("黑发", "黑发", "black hair", "黒髪");
            Add("纹身", "纹身", "tattoo", "タトゥー", "入れ墨");

            // 画质 / 来源
            Add("高清", "高清", "HD", "high definition", "高画質");
            Add("4K", "4K", "4k", "UHD");
            Add("无码", "无码", "uncensored", "無修正");
            Add("有码", "有码", "censored", "修正あり");
            Add("字幕", "字幕", "subtitled", "字幕あり");
        }

        private static void Add(string canonical, params string[] synonyms)
        {
            if (!_groups.ContainsKey(canonical))
                _groups[canonical] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string s in synonyms) {
                _groups[canonical].Add(s);
                _toCanonical[s] = canonical;
            }
        }

        /// <summary>
        /// 把标签归一化为规范名。命中映射表返回规范名，否则原样返回。
        /// </summary>
        public static string ToSimplified(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;
            bool changed = false;
            char[] chars = text.ToCharArray();
            for (int i = 0; i < chars.Length; i++) {
                if (_t2s.TryGetValue(chars[i], out char simplified)) {
                    chars[i] = simplified;
                    changed = true;
                }
            }
            return changed ? new string(chars) : text;
        }

        public static string Canonicalize(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return tag;
            string raw = tag.Trim();
            if (_toCanonical.TryGetValue(raw, out string canonical))
                return canonical;
            string t = ToSimplified(raw);
            if (_toCanonical.TryGetValue(t, out canonical))
                return canonical;
            return t;
        }

        /// <summary>
        /// 判断两个标签是否同义（归一化后相同）。
        /// </summary>
        public static bool Same(string a, string b)
        {
            return string.Equals(Canonicalize(a), Canonicalize(b), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 返回所有已知同义词组（供 AI 兜底合并时参考，或导出）。
        /// </summary>
        public static IEnumerable<KeyValuePair<string, HashSet<string>>> Groups => _groups;
    }
}