using Jvedio.Entity;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Jvedio.App;

namespace Jvedio.Core.AIVision
{
    /// <summary>
    /// AI 视觉类别识别批量任务管理：支持取消、进度回调、最多 2 并发，
    /// 任务运行中再次提交会排队等待而不是报错。
    /// </summary>
    public class VisionTagManager
    {
        private static readonly VisionTagManager _instance = new VisionTagManager();
        public static VisionTagManager Instance => _instance;

        private readonly VisionTagger _tagger = new VisionTagger();
        private readonly object _sync = new object();
        private readonly SemaphoreSlim _runLock = new SemaphoreSlim(1, 1);
        private readonly List<CancellationTokenSource> _waiting = new List<CancellationTokenSource>();
        private CancellationTokenSource _cts;
        private volatile bool _running;
        private volatile bool _queued;

        /// <summary>运行中或排队中。</summary>
        public bool Running => _running || _queued;

        /// <summary>任务结束（完成或取消）后触发，参数为本次成功写入类别的视频 DataID。</summary>
        public event Action<List<long>> OnCompleted;

        public void Cancel()
        {
            lock (_sync) {
                foreach (var waiting in _waiting) {
                    try { waiting.Cancel(); } catch (ObjectDisposedException) { }
                }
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
        /// 对一批视频做识别并写入类别。已有任务运行时排队等待，排队中的任务也可被取消。
        /// </summary>
        public async Task RunAsync(IEnumerable<Video> videos)
        {
            var list = videos?.Where(v => v != null).ToList() ?? new List<Video>();
            if (list.Count == 0)
                return;
            if (!VisionTagger.IsConfigured)
                throw new InvalidOperationException("AI 视觉配置不完整：请填写 BaseUrl 和 Model");

            var cts = new CancellationTokenSource();
            lock (_sync) {
                if (_running) {
                    _waiting.Add(cts);
                    _queued = true;
                } else {
                    _running = true;
                    _cts = cts;
                }
            }

            try {
                await _runLock.WaitAsync(cts.Token);
            } catch (OperationCanceledException) {
                lock (_sync) {
                    _waiting.Remove(cts);
                    _queued = _waiting.Count > 0;
                    if (ReferenceEquals(_cts, cts)) {
                        _cts = null;
                        _running = false;
                    }
                }
                cts.Dispose();
                Logger.Info("[AIVision] 排队中的识别任务已取消");
                return;
            }
            lock (_sync) {
                _waiting.Remove(cts);
                _queued = _waiting.Count > 0;
                _running = true;
                _cts = cts;
            }

            var successIds = new List<long>();
            var listLock = new object();
            bool canceled = false;
            try {
                AITagProgress.Current.Start(list.Count);
                // ponytail: 固定 2 并发，够用；吞吐不够再做成配置
                var queue = new ConcurrentQueue<Video>(list);
                int workerCount = Math.Min(2, list.Count);
                var workers = new List<Task>();
                for (int w = 0; w < workerCount; w++) {
                    workers.Add(Task.Run(async () => {
                        while (!cts.IsCancellationRequested) {
                            if (!queue.TryDequeue(out Video v))
                                break;
                            string title = VideoTitle(v);
                            try {
                                List<string> categories = await _tagger.TagVideoAsync(v, cts.Token);
                                lock (listLock) successIds.Add(v.DataID);
                                AITagProgress.Current.AddSuccess(title, categories);
                                Logger.Info($"[AIVision] {title} => {string.Join(", ", categories)}");
                            } catch (OperationCanceledException) when (cts.IsCancellationRequested) {
                                AITagProgress.Current.AddCanceled(title);
                                lock (listLock) canceled = true;
                                Logger.Info($"[AIVision] {title} 已取消");
                                break;
                            } catch (Exception ex) {
                                AITagProgress.Current.AddFailure(title, ex.Message);
                                Logger.Error($"[AIVision] {title} 失败: {ex.Message}");
                            }
                        }
                    }));
                }
                await Task.WhenAll(workers);
                if (cts.IsCancellationRequested)
                    lock (listLock) canceled = true;
            } finally {
                lock (_sync) {
                    if (ReferenceEquals(_cts, cts))
                        _cts = null;
                    _running = false;
                }
                try {
                    TagLibrary.InvalidateExistingNamesCache();
                } catch { }
                try {
                    AITagProgress.Current.Finish(canceled);
                } catch (Exception ex) {
                    Logger.Error($"[AIVision] 更新完成状态失败: {ex.Message}");
                }
                try {
                    OnCompleted?.Invoke(successIds);
                } catch (Exception ex) {
                    Logger.Error($"[AIVision] 完成刷新失败: {ex.Message}");
                }
                cts.Dispose();
                _runLock.Release();
            }
        }
    }
}
