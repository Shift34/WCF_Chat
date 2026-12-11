namespace ChatClient.Cross
{
    /// <summary>
    /// Адрес SignalR-хаба. Переопределение: переменная окружения CHAT_HUB_URL
    /// (например localhost:8080 или 10.0.2.2 для эмулятора с сервером на ПК).
    /// </summary>
    public static class ChatHubConfig
    {
        public const string DefaultHubUrl = "http://72.56.77.55:8080/chat";

        public static string Resolve()
        {
            string env = Environment.GetEnvironmentVariable("CHAT_HUB_URL");
            if (!string.IsNullOrWhiteSpace(env))
                return env.Trim();

            return DefaultHubUrl;
        }
    }
}