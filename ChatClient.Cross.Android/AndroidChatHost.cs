using ChatClient;
using ChatClient.Cross.Hosting;

namespace ChatClient.Cross.Android
{
    public sealed class AndroidChatHost : IChatClientHost
    {
        public IVideoFrameSource CreateVideoFrameSource() => new AndroidVideoFrameSource();

        public SimpleVoiceCall CreateVoiceCall(ChatHubClient hubClient, int userId) =>
            new SimpleVoiceCall(hubClient, userId, new AndroidVoiceAudioBackend());
    }
}