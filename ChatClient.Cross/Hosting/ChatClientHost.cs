using ChatClient;

namespace ChatClient.Cross.Hosting
{
    public interface IChatClientHost
    {
        IVideoFrameSource CreateVideoFrameSource();
        SimpleVoiceCall CreateVoiceCall(ChatHubClient hubClient, int userId);
    }

    public static class ChatClientHost
    {
        public static IChatClientHost Current { get; set; }
    }
}