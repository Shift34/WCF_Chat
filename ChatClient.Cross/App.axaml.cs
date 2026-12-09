using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ChatClient;
using ChatClient.Cross.Hosting;
using ChatClient.Cross.Services;

namespace ChatClient.Cross
{
    public partial class App : Application
    {
        public static ChatApplicationService ChatService { get; private set; }

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            var postUi = new Action<Action>(action => Dispatcher.UIThread.Post(action));
            var host = ChatClientHost.Current;
            var videoSource = host?.CreateVideoFrameSource() ?? new NullVideoFrameSource();
            ChatService = new ChatApplicationService(
                videoSource,
                postUi,
                voiceCallFactory: host == null ? null : host.CreateVoiceCall);

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.MainWindow = new MainWindow();
                _ = ChatService.InitializeAsync();
            }
            else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
            {
                single.MainView = new MainView();
                _ = ChatService.InitializeAsync();
            }

            base.OnFrameworkInitializationCompleted();
        }
    }
}