using Jvedio.Entity;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Jvedio.App;

namespace Jvedio.Core.AIVision
{
    /// <summary>
    /// AI 视觉类别识别批量任务管理：串行处理视频列表，支持取消与进度结果回调。
    /// </summary>
    public class VisonTagManager
    {
        private static readonly VisonTagManager _instance = new VisonTagManager();
        public static VisonTagManager Instance => _instance;

        private readonly VisonTagger _tagger = new VisonTagger();
        private readonly object _sync = new object();
        private CancellationTokenSource _cts;
        private volatile bool _running;

        public bool Running => _running;

        /// <summary>任务结束（完成或取消）后触发，参数为本次成功写入类别的视频 DataID。</summary>
        public event Action<List<long>> OnCompleted;

        public void Cancel()
        {
            lock (_sync) {
                if (_cts == null)
                    return;
                try {
                    _cts.Cancel();
                } catch (ObjectDisposedException) {
                    // 任务刚好结束，忽略
                }
            }
        }

        private static string VideoTitle(Video video)
        {
            if (!string.IsNullOrWhiteSpace(video.VID))
                return video.VID;
            string name = Path.GetFileName(video.Path);
            return string.IsNullOrWhiteSpace(name) ? video.DataID.ToString() : name;
        }

        /// <summary>
        /// 对一批视频做识别并写入类别。
        /// </summary>
        public async Task RunAsync(IEnumerable<Video> videos)
        {
            var list = videos?.Where(v => v != null).ToList() ?? new List<Video>();
            var cts = new CancellationTokenSource();
            lock (_sync) {
                if (_running) {
                    cts.Dispose();
                    throw new InvalidOperationException("已有识别任务在运行");
                }
                _running = true;
                _cts = cts;
            }

            var successIds = new List<long>();
            bool canceled = false;
            try {
                AITagProgress.Current.Start(list.Count);
                foreach (Video video in list) {
                    if (cts.IsCancellationRequested) {
                        canceled = true;
                        break;
                    }
                    string title = VideoTitle(video);
                    try {
                        List<string> categories = await _tagger.TagVideoAsync(video, cts.Token);
                        successIds.Add(video.DataID);
                        AITagProgress.Current.AddSuccess(title, categories);
                        Logger.Info($"[AIVision] {title} => {string.Join(", ", categories)}");
                    } catch (OperationCanceledException) when (cts.IsCancellationRequested) {
                        AITagProgress.Current.AddCanceled(title);
                        canceled = true;
                        Logger.Info($"[AIVision] {title} 已取消");
                        break;
                    } catch (Exception ex) {
                        AITagProgress.Current.AddFailure(title, ex.Message);
                        Logger.Error($"[AIVision] {title} 失败: {ex.Message}");
                    }
                }
            } finally {
                lock (_sync) {
                    if (ReferenceEquals(_cts, cts))
                        _cts = null;
                    _running = false;
                }
                try {
                    AITagProgress.Current.Finish(canceled);
                } catch (Exception ex) {
                    Logger.Error($"[AIVision] 更新完成状态失败: {ex.Message}");
                }
                cts.Dispose();
                try {
                    OnCompleted?.Invoke(successIds);
                } catch (Exception ex) {
                    Logger.Error($"[AIVision] 完成刷新失败: {ex.Message}");
                }
            }
        }
    }
}
