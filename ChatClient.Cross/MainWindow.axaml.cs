using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace ChatClient.Cross
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            PropertyChanged += (_, e) =>
            {
                if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
            };
        }

        private void Title_PointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || InsideButton(e.Source))
                return;

            if (e.ClickCount >= 2)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                return;
            }

            BeginMoveDrag(e);
        }

        private void Maximize_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void Close_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();

        private static bool InsideButton(object source)
        {
            var node = source as StyledElement;
            while (node != null)
            {
                if (node is Button)
                    return true;
                node = node.Parent;
            }

            return false;
        }
    }
}
