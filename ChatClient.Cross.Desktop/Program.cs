using Avalonia;
using ChatClient.Cross;
using ChatClient.Cross.Hosting;

namespace ChatClient.Cross.Desktop
{
    internal static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            ChatClientHost.Current = new DesktopChatHost();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace();
    }
}
