using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace ChatClient
{
    public sealed class ChatHubClient : IDisposable
    {
        private readonly HubConnection _connection;
        private readonly Action<Action> _post;

        public ChatHubClient(string url, Action<Action> postUi = null)
        {
            if (postUi != null)
            {
                _post = postUi;
            }
            else
            {
                var ui = SynchronizationContext.Current ?? new SynchronizationContext();
                _post = action => ui.Post(_ => action(), null);
            }
            _connection = new HubConnectionBuilder()
                .WithUrl(url, options =>
                {
                    options.Transports = HttpTransportType.WebSockets;
                    options.ApplicationMaxBufferSize = 1024 * 1024;
                    options.TransportMaxBufferSize = 1024 * 1024;
                })
                .AddMessagePackProtocol()
                .Build();

            _connection.On<byte[], byte[]>("GetConnectionAndPublicKey",
                (publicKey, signPublicKey) => Post(() => GetConnectionAndPublicKey?.Invoke(publicKey, signPublicKey)));
            _connection.On<bool, int>("GetConnectionProtocol",
                (state, peerId) => Post(() => GetConnectionProtocol?.Invoke(state, peerId)));
            _connection.On<string, int>("EstablishDirectLink",
                (host, port) => Post(() => EstablishDirectLink?.Invoke(host, port)));
            _connection.On<byte[], byte[]>("CompareHMAC",
                (key, hmac) => Post(() => CompareHMAC?.Invoke(key, hmac)));
            _connection.On<byte[]>("SessionAuth",
                blob => Post(() => SessionAuth?.Invoke(blob)));
            _connection.On<byte[], int>("SessionConfirm",
                (tag, peerId) => Post(() => SessionConfirm?.Invoke(tag, peerId)));
            _connection.On("LeftChat",
                () => Post(() => LeftChat?.Invoke()));
            _connection.On<string>("MessageNotification",
                message => Post(() => MessageNotification?.Invoke(message)));
            _connection.On<byte[], string, byte[]>("MessageCallBack",
                (hmac, message, bytes) => Post(() => MessageCallBack?.Invoke(hmac, message, bytes)));
            _connection.On<byte[], string, byte[], byte[]>("MessageCallBackSigned",
                (hmac, message, bytes, signature) => Post(() => MessageCallBackSigned?.Invoke(hmac, message, bytes, signature)));
            _connection.On<int, string, int>("IncomingCall",
                (fromUserId, callerIP, callerPort) => Post(() => IncomingCall?.Invoke(fromUserId, callerIP, callerPort)));
            _connection.On<int, bool, string, int>("CallAnswered",
                (fromUserId, accept, answererIP, answererPort) => Post(() => CallAnswered?.Invoke(fromUserId, accept, answererIP, answererPort)));
            _connection.On<int>("CallEnded",
                fromUserId => Post(() => CallEnded?.Invoke(fromUserId)));
            _connection.On<int, byte[]>("ReceiveVoice",
                (fromUserId, voiceData) => ReceiveVoice?.Invoke(fromUserId, voiceData));
            _connection.On<int, byte[], byte[]>("ReceiveVoiceKeys",
                (fromUserId, sessionKey, iv) => Post(() => ReceiveVoiceKeys?.Invoke(fromUserId, sessionKey, iv)));
            _connection.On<int, byte[]>("ReceiveVideoKeys",
                (fromUserId, blob) => Post(() => ReceiveVideoKeys?.Invoke(fromUserId, blob)));
            _connection.On<int, string, int>("ReceiveVideoInvite",
                (fromUserId, host, port) => Post(() => ReceiveVideoInvite?.Invoke(fromUserId, host, port)));
            _connection.On<int, bool, string, int>("ReceiveVideoAccept",
                (fromUserId, accept, host, port) => Post(() => ReceiveVideoAccept?.Invoke(fromUserId, accept, host, port)));
            _connection.On<int, byte[]>("ReceiveVideo",
                (fromUserId, packet) => ReceiveVideo?.Invoke(fromUserId, packet));
        }

        public bool IsConnected => _connection.State == HubConnectionState.Connected;

        public event Action<byte[], byte[]> GetConnectionAndPublicKey;
        public event Action<bool, int> GetConnectionProtocol;
        public event Action<string, int> EstablishDirectLink;
        public event Action<byte[], byte[]> CompareHMAC;
        public event Action<byte[]> SessionAuth;
        public event Action<byte[], int> SessionConfirm;
        public event Action LeftChat;
        public event Action<string> MessageNotification;
        public event Action<byte[], string, byte[]> MessageCallBack;
        public event Action<byte[], string, byte[], byte[]> MessageCallBackSigned;
        public event Action<int, string, int> IncomingCall;
        public event Action<int, bool, string, int> CallAnswered;
        public event Action<int> CallEnded;
        public event Action<int, byte[]> ReceiveVoice;
        public event Action<int, byte[], byte[]> ReceiveVoiceKeys;
        public event Action<int, byte[]> ReceiveVideoKeys;
        public event Action<int, string, int> ReceiveVideoInvite;
        public event Action<int, bool, string, int> ReceiveVideoAccept;
        public event Action<int, byte[]> ReceiveVideo;

        public Task StartAsync() => _connection.StartAsync();

        public Task<int> CreateUserAsync(byte[] publicKey, byte[] signPublicKey) =>
            Invoke<int>("CreateUser", publicKey, signPublicKey);

        public Task ConnectAsync(int myId) => Invoke("Connect", myId);

        public Task DisconnectAsync(int identificator) => Invoke("Disconnect", identificator);

        public Task RemoveUserSearchAsync(int identificator) => Invoke("RemoveUserSearch", identificator);

        public Task SendSignedMessageAsync(byte[] hmac, byte[] message, byte[] signature, int identificator) =>
            Invoke("SendSignedMessage", hmac, message, signature, identificator);

        public Task SendHashProtocolAsync(byte[] key, byte[] hmac, int id) =>
            Invoke("SendHashProtocol", key, hmac, id);

        public Task SendHashEqualsAsync(bool state, int id) => Invoke("SendHashEquals", state, id);

        public Task SendSessionAuthAsync(int id, byte[] blob) => Invoke("SendSessionAuth", id, blob);

        public Task SendSessionConfirmAsync(byte[] tag, int id) => Invoke("SendSessionConfirm", tag, id);

        public Task SendCallRequestAsync(int userId, string callerIP, int callerPort) =>
            Invoke("SendCallRequest", userId, callerIP, callerPort);

        public Task SendCallAnswerAsync(int userId, bool accept, string answererIP, int answererPort) =>
            Invoke("SendCallAnswer", userId, accept, answererIP, answererPort);

        public Task SendCallEndAsync(int userId) => Invoke("SendCallEnd", userId);

        public void RelayVoice(int fromUserId, byte[] voiceData)
        {
            _ = _connection.SendAsync("RelayVoice", fromUserId, voiceData);
        }

        public Task RelayVoiceAsync(int fromUserId, byte[] voiceData) =>
            _connection.SendAsync("RelayVoice", fromUserId, voiceData);

        public Task SendVoiceKeysAsync(int fromUserId, byte[] sessionKey, byte[] iv) =>
            Invoke("SendVoiceKeys", fromUserId, sessionKey, iv);

        public void SendVideoKeys(int fromUserId, byte[] blob)
        {
            _ = _connection.SendAsync("SendVideoKeys", fromUserId, blob);
        }

        public void SendVideoInvite(int fromUserId, string host, int port)
        {
            _ = _connection.SendAsync("SendVideoInvite", fromUserId, host ?? string.Empty, port);
        }

        public void SendVideoAccept(int fromUserId, bool accept, string host, int port)
        {
            _ = _connection.SendAsync("SendVideoAccept", fromUserId, accept, host ?? string.Empty, port);
        }

        public void RelayVideo(int fromUserId, byte[] packet)
        {
            _ = _connection.SendAsync("RelayVideo", fromUserId, packet);
        }

        public Task RegisterDirectEndpointAsync(int userId, string host, int port) =>
            Invoke("RegisterDirectEndpoint", userId, host, port);

        public Task NotifyDirectLinkReadyAsync(int userId) =>
            Invoke("NotifyDirectLinkReady", userId);

        public Task RefreshDirectLinkAsync(int userId) =>
            Invoke("RefreshDirectLink", userId);

        public void Dispose()
        {
            try
            {
                if (_connection.State != HubConnectionState.Disconnected)
                    _connection.StopAsync().GetAwaiter().GetResult();

                _connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
            }
        }

        private void Post(Action action)
        {
            _post(action);
        }

        private Task<T> Invoke<T>(string method, params object[] args) =>
            _connection.InvokeCoreAsync<T>(method, args ?? Array.Empty<object>());

        private Task Invoke(string method, params object[] args) =>
            _connection.InvokeCoreAsync(method, args ?? Array.Empty<object>());
    }
}
