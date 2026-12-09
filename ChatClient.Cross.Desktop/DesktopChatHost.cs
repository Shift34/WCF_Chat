using ChatClient;
using ChatClient.Cross.Hosting;

namespace ChatClient.Cross.Desktop
{
    public sealed class DesktopChatHost : IChatClientHost
    {
        public IVideoFrameSource CreateVideoFrameSource() => new WindowsVideoFrameSource();

        public SimpleVoiceCall CreateVoiceCall(ChatHubClient hubClient, int userId) =>
            new SimpleVoiceCall(hubClient, userId);
    }
}