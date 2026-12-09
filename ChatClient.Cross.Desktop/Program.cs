using Avalonia;
using ChatClient.Cross;

namespace ChatClient.Cross.Desktop
{
    internal static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            CallDevices.Shared = new DesktopCallDevices();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace();
    }
}
