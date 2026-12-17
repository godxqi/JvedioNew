using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;

namespace Jvedio.Core.AIVision
{
    public class AITagResult
    {
        public string Title { get; set; }
        public string StatusText { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// AI 识别共享状态：进度、结果与最终汇总，供进度窗和主窗口状态栏绑定。
    /// 所有状态变更统一切回 UI 线程。
    /// </summary>
    public class AITagProgress : INotifyPropertyChanged
    {
        private static readonly AITagProgress _current = new AITagProgress();
        public static AITagProgress Current => _current;

        private readonly object _directLock = new object();

        private int _done;
        private int _total;
        private int _success;
        private int _failed;
        private int _canceled;
        private bool _active;
        private bool _running;
        private string _text = "";

        public ObservableCollection<AITagResult> Results { get; } =
            new ObservableCollection<AITagResult>();

        public int Done { get => _done; set { _done = value; OnPropertyChanged(); } }
        public int Total { get => _total; set { _total = value; OnPropertyChanged(); } }
        public int Success { get => _success; set { _success = value; OnPropertyChanged(); } }
        public int Failed { get => _failed; set { _failed = value; OnPropertyChanged(); } }
        public int Canceled { get => _canceled; set { _canceled = value; OnPropertyChanged(); } }
        public bool Active { get => _active; set { _active = value; OnPropertyChanged(); } }
        public bool Running { get => _running; set { _running = value; OnPropertyChanged(); } }
        public string Text { get => _text; set { _text = value; OnPropertyChanged(); } }

        private void OnUI(Action action)
        {
            // 每次取当前 dispatcher，避免单例在 Application 创建前/后台线程首次访问时永远为 null
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) {
                lock (_directLock)
                    action();
                return;
            }
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;
            if (dispatcher.CheckAccess())
                action();
            else {
                try {
                    dispatcher.BeginInvoke(action);
                } catch (InvalidOperationException) {
                    // 应用正在关闭
                }
            }
        }

        public void Start(int total)
        {
            OnUI(() => {
                Results.Clear();
                Total = total;
                Done = 0;
                Success = 0;
                Failed = 0;
                Canceled = 0;
                Active = true;
                Running = true;
                Text = $"正在识别：0 / {total}";
            });
        }

        public void AddSuccess(string title, List<string> categories)
        {
            OnUI(() => {
                Results.Add(new AITagResult {
                    Title = title,
                    StatusText = "成功",
                    Detail = categories != null && categories.Count > 0
                        ? string.Join("、", categories)
                        : "未识别出类别",
                });
                Success++;
                Done++;
                Text = $"正在识别：{Done} / {Total}";
            });
        }

        public void AddFailure(string title, string error)
        {
            OnUI(() => {
                Results.Add(new AITagResult {
                    Title = title,
                    StatusText = "失败",
                    Detail = error,
                });
                Failed++;
                Done++;
                Text = $"正在识别：{Done} / {Total}";
            });
        }

        public void AddCanceled(string title)
        {
            OnUI(() => {
                Results.Add(new AITagResult {
                    Title = title,
                    StatusText = "已取消",
                    Detail = "",
                });
                Canceled++;
                Done++;
                Text = $"正在识别：{Done} / {Total}";
            });
        }

        public void Finish(bool canceled)
        {
            OnUI(() => {
                Active = false;
                Running = false;
                if (canceled)
                    Text = $"已取消：成功 {Success}，失败 {Failed}，取消 {Canceled}，未处理 {Math.Max(0, Total - Done)}";
                else if (Failed == 0)
                    Text = $"识别完成：共 {Total} 个，全部成功";
                else
                    Text = $"识别完成：共 {Total} 个，成功 {Success}，失败 {Failed}";
            });
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
