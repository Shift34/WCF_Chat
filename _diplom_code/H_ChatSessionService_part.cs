using Microsoft.AspNetCore.SignalR;

namespace ChatServer
{
    public class ChatSessionService
    {
        private readonly object _lock = new object();
        private readonly IHubContext<ChatHub> _hub;
        private readonly Dictionary<int, ServerUser> _usersSearch = new Dictionary<int, ServerUser>();
        private readonly Dictionary<int, ServerUser> _usersFound = new Dictionary<int, ServerUser>();
        private readonly Dictionary<int, ServerUser> _usersNoSearch = new Dictionary<int, ServerUser>();
        private readonly Queue<ServerUser> _queue = new Queue<ServerUser>();
        private int _nextId;

        public ChatSessionService(IHubContext<ChatHub> hub)
        {
            _hub = hub;
        }

        public int CreateUser(string connectionId, byte[] publicKey, byte[] signPublicKey)
        {
            lock (_lock)
            {
                var user = new ServerUser
                {
                    ID = _nextId++,
                    ConnectionId = connectionId,
                    PublicKey = publicKey,
                    SignPublicKey = signPublicKey,
                    ID1 = -1
                };
                _usersNoSearch.Add(user.ID, user);
                return user.ID;
            }
        }

        public async Task Connect(string connectionId, int myId)
        {
            ServerUser user;
            ServerUser? peer = null;

            lock (_lock)
            {
                if (!_usersNoSearch.TryGetValue(myId, out user!))
                    return;

                BindConnection(user, connectionId);
                _usersNoSearch.Remove(myId);
                _usersSearch.Add(myId, user);

                if (_queue.Count > 0)
                {
                    peer = _queue.Dequeue();
                    peer.ID1 = user.ID;
                    user.ID1 = peer.ID;
                    _usersSearch.Remove(user.ID);
                    _usersSearch.Remove(peer.ID);
                    _usersFound.Add(user.ID, user);
                    _usersFound.Add(peer.ID, peer);
                }
                else
                {
                    _queue.Enqueue(user);
                }
            }

            if (peer != null)
            {
                // Ключи передаются как есть. Сервер их не удостоверяет: клиент считает посредника
                // недоверенным и аутентифицирует сеанс кодом из секрета VKO, а не флагом сервера.
                await Send(user, "GetConnectionAndPublicKey", peer.PublicKey, peer.SignPublicKey);
                await Send(peer, "GetConnectionAndPublicKey", user.PublicKey, user.SignPublicKey);
                return;
            }

            await Send(user, "GetConnectionAndPublicKey", null, null);
        }

        public async Task Disconnect(string connectionId, int identificator)
        {
            ServerUser? peer = null;
            ServerUser? user;

            lock (_lock)
            {
                if (!_usersFound.TryGetValue(identificator, out user))
                    return;

                BindConnection(user, connectionId);

                if (user.ID1 != -1 && _usersFound.TryGetValue(user.ID1, out peer))
                {
                    peer.ID1 = -1;
                    user.ID1 = -1;
                }

                _usersFound.Remove(identificator);
                user.InCall = false;
                user.DirectHost = string.Empty;
                user.DirectPort = 0;
                user.DirectLinkReady = false;
                user.DirectP2PActive = false;
                _usersNoSearch[user.ID] = user;
            }

            if (peer != null)
            {
                string answer = DateTime.Now.ToShortTimeString() + ": Собеседник покинул чат";
                await Send(peer, "MessageNotification", answer);
                await Send(peer, "LeftChat");
            }
        }

        public Task RemoveUserSearch(string connectionId, int identificator)
        {
            lock (_lock)
            {
                if (!_usersSearch.TryGetValue(identificator, out var user))
                    return Task.CompletedTask;

                BindConnection(user, connectionId);

                int initialCount = _queue.Count;
                for (int i = 0; i < initialCount; i++)
                {
                    ServerUser current = _queue.Dequeue();
                    if (current != user)
                        _queue.Enqueue(current);
                }

                _usersSearch.Remove(identificator);
                _usersNoSearch[user.ID] = user;
            }

            return Task.CompletedTask;
        }

        public async Task SendMessage(int identificator, byte[] hmac, byte[] message)
        {
            ServerUser? user;
            ServerUser? peer;
            string time = DateTime.Now.ToShortTimeString();

            lock (_lock)
            {
                if (!_usersFound.TryGetValue(identificator, out user) || user.ID1 == -1)
                    return;
                _usersFound.TryGetValue(user.ID1, out peer);
            }

            if (user == null || peer == null)
                return;

            await Send(user, "MessageCallBack", hmac, time + ": Я:  ", message);
            await Send(peer, "MessageCallBack", hmac, time + ": Собеседник:  ", message);
        }

        public async Task SendSignedMessage(int identificator, byte[] hmac, byte[] message, byte[] signature)
        {
            ServerUser? peer;
            string time = DateTime.Now.ToShortTimeString();

            lock (_lock)
            {
                if (!_usersFound.TryGetValue(identificator, out var user) || user.ID1 == -1)
                    return;
                if (!_usersFound.TryGetValue(user.ID1, out peer))
                    return;
                if (user.DirectP2PActive && peer.DirectP2PActive)
                    return;
            }

            if (peer == null)
                return;

            await Send(peer, "MessageCallBackSigned", hmac, time + ": Собеседник:  ", message, signature);
        }

        public async Task SendHashProtocol(int id, byte[] key, byte[] hmac)
        {
            ServerUser? peer;
            lock (_lock)
            {
                if (!_usersFound.TryGetValue(id, out var user) || user.ID1 == -1)
                    return;
                _usersFound.TryGetValue(user.ID1, out peer);
            }

            if (peer == null)
                return;

            await Send(peer, "CompareHMAC", key, hmac);
        }

        public async Task SendSessionAuth(int id, byte[] blob)
        {
            ServerUser? peer;
            lock (_lock)
            {
                if (!_usersFound.TryGetValue(id, out var user) || user.ID1 == -1)
                    return;
                _usersFound.TryGetValue(user.ID1, out peer);
            }

            if (peer == null || blob == null || blob.Length == 0 || blob.Length > 4096)
                return;

            await Send(peer, "SessionAuth", blob);
        }

        public async Task SendHashEquals(int id, bool state)
        {
            ServerUser? user;
            ServerUser? peer;
            lock (_lock)
            {
                if (!_usersFound.TryGetValue(id, out user) || user.ID1 == -1)
                    return;
                _usersFound.TryGetValue(user.ID1, out peer);
            }

            if (user == null || peer == null)
                return;

            await Send(user, "GetConnectionProtocol", state, user.ID1);
            await Send(peer, "GetConnectionProtocol", state, peer.ID1);
        }

        public async Task SendSessionConfirm(int id, byte[] tag)
        {
            ServerUser? peer;
            int senderId;
            lock (_lock)
            {
                if (!_usersFound.TryGetValue(id, out var user) || user.ID1 == -1)
                    return;
                senderId = user.ID;
                _usersFound.TryGetValue(user.ID1, out peer);
            }

            if (peer == null)
                return;

            await Send(peer, "SessionConfirm", tag ?? Array.Empty<byte>(), senderId);
        }

        public async Task RegisterDirectEndpoint(string connectionId, int userId, string host, int port)
        {
            ServerUser? user;
            ServerUser? peer;

            lock (_lock)
            {
                if (!_usersFound.TryGetValue(userId, out user!))
                    return;

                BindConnection(user, connectionId);
                user.DirectHost = host ?? string.Empty;
                user.DirectPort = port;
                user.DirectLinkReady = false;
                user.DirectP2PActive = false;

                if (user.ID1 == -1 || !_usersFound.TryGetValue(user.ID1, out peer))
                    peer = null;
                else
                {
                    peer.DirectLinkReady = false;
                    peer.DirectP2PActive = false;
                }
            }

            if (peer != null)
                await TryNotifyDirectLink(user, peer);
        }

        public async Task RefreshDirectLink(string connectionId, int userId)
        {
            ServerUser? user;
            ServerUser? peer;

