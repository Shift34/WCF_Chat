using Avalonia.Controls;

namespace ChatClient.Cross
{
    public partial class IncomingCallView : UserControl
    {
        public event EventHandler Accepted;
        public event EventHandler Declined;

        public IncomingCallView()
        {
            InitializeComponent();
        }

        public void Show() => IsVisible = true;
        public void Hide() => IsVisible = false;

        public void SetSubtitle(string text) => Subtitle.Text = text;

        private void Accept_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => Accepted?.Invoke(this, EventArgs.Empty);
        private void Decline_Click(object sender, Avalonia.Interactivity.RoutedEventArgs e) => Declined?.Invoke(this, EventArgs.Empty);
    }
}
