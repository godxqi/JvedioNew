using Jvedio.Core.Config.Base;

namespace Jvedio.Core.Config
{
    /// <summary>
    /// AI 视觉类别识别配置。使用 OpenAI 兼容的多模态接口
    /// (POST {BaseUrl}/chat/completions)，可对接 OpenAI / DeepSeek /
    /// OpenRouter / 本地 Ollama / vLLM 等任意兼容服务。
    /// </summary>
    public class AIVisionConfig : AbstractConfig
    {
        private AIVisionConfig() : base("AIVisionConfig")
        {
            AutoTagAfterScan = false;
            FrameCount = 1;
            MaxTagsPerVideo = 6;
            TimeoutSeconds = 120;
        }

        private static AIVisionConfig _instance = null;

        public static AIVisionConfig CreateInstance()
        {
            if (_instance == null)
                _instance = new AIVisionConfig();

            return _instance;
        }

        /// <summary>
        /// OpenAI 兼容接口地址，例如 https://api.openai.com/v1
        /// 或 http://localhost:11434/v1 (Ollama)
        /// </summary>
        public string BaseUrl { get; set; }

        /// <summary>
        /// API Key，本地服务可留空
        /// </summary>
        public string ApiKey { get; set; }

        /// <summary>
        /// 视觉模型名，例如 gpt-4o-mini / qwen2.5-vl / llava
        /// </summary>
        public string Model { get; set; }

        /// <summary>
        /// 扫描入库后是否自动识别类别
        /// </summary>
        public bool AutoTagAfterScan { get; set; }

        /// <summary>
        /// 每个视频截取多少帧送给模型（1~4）
        /// </summary>
        public int FrameCount { get; set; }

        /// <summary>
        /// 单个视频最多识别多少个类别
        /// </summary>
        public int MaxTagsPerVideo { get; set; }

        /// <summary>
        /// 单次请求超时（秒）
        /// </summary>
        public int TimeoutSeconds { get; set; }
    }
}