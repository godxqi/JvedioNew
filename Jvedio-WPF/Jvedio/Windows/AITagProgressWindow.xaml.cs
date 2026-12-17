using System.Windows;
using Jvedio.Core.AIVision;

namespace Jvedio.Windows
{
    public partial class AITagProgressWindow : Window
    {
        private static AITagProgressWindow _instance;

        public AITagProgressWindow()
        {
            InitializeComponent();
            DataContext = AITagProgress.Current;
            Closed += (s, e) => {
                if (ReferenceEquals(_instance, this))
                    _instance = null;
            };
        }

        public static void ShowOrActivate()
        {
            if (_instance == null) {
                _instance = new AITagProgressWindow();
                if (Application.Current?.MainWindow != null &&
                    !ReferenceEquals(Application.Current.MainWindow, _instance))
                    _instance.Owner = Application.Current.MainWindow;
                _instance.Show();
            } else {
                if (_instance.WindowState == WindowState.Minimized)
                    _instance.WindowState = WindowState.Normal;
                _instance.Activate();
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            VisionTagManager.Instance.Cancel();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
