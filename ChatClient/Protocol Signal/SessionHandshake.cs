using ChatClient.Protocol_Signal;
using System;
using System.Text;

namespace ChatClient.ProtocolSignal
{
    /// <summary>
    /// Согласование сеанса по Р 50.1.113—2016.
    ///
    /// Сервер — недоверенный посредник. Он видит открытые ключи, UKM и шифртекст
    /// и может подменить открытые ключи своими, прежде чем передать их сторонам.
    /// Подмена только эфемерного ключа ломает подпись транскрипта долговременным ключом.
    /// Подмена и эфемерного, и долговременного ключа даёт серверу два разных секрета VKO,
    /// по одному с каждой стороной, и тогда он читает трафик.
    /// Код аутентификации выводится из секрета VKO и канонического контекста.
    /// Он совпадает у обеих сторон только если секрет один и тот же, то есть сервер ключи не подменял.
    /// Сверка кода вне чата — это и есть аутентификация сеанса: в протоколе нет заранее известного
    /// ключа собеседника, поэтому чисто внутри канала активную подмену первой встречи не обнаружить.
    /// Флаг сервера «рукопожатие успешно» не открывает канал. Его открывает HMAC на ключе имитозащиты.
    /// </summary>
    public sealed class SessionHandshake
    {
        public const int UkmSize = 16;
        private static readonly byte[] Label = Encoding.ASCII.GetBytes("R50.1.113-handshake-v2");
        private static readonly byte[] ContextLabel = Encoding.ASCII.GetBytes("R50.1.113-context-v1");
        private static readonly byte[] ConfirmLabel = Encoding.ASCII.GetBytes("R50.1.113-confirm-v1");
        private static readonly byte[] SasLabel = Encoding.ASCII.GetBytes("session-sas");

        private static byte[] CreateUkm()
        {
            var ukm = new byte[UkmSize];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
                rng.GetBytes(ukm);
            if (ukm[0] == 0 && ukm[1] == 0)
                ukm[0] = 1;
            return ukm;
        }

        public byte[] OwnUkm { get; } = CreateUkm();
        public byte[] PeerUkm { get; private set; }
        public byte[] CombinedUkm { get; private set; }
        public byte[] CanonicalContext { get; private set; }
        public string SafetyNumber { get; private set; }

        public byte[] CreateOffer(GostSignature signature, byte[] ownId, byte[] ownEph, byte[] peerId, byte[] peerEph)
        {
            byte[] transcript = Transcript(ownId, ownEph, peerId, peerEph, OwnUkm);
            return signature.Sign(transcript);
        }

        public bool AcceptPeer(GostSignature signature, byte[] ownId, byte[] ownEph, byte[] peerId, byte[] peerEph, byte[] peerUkm, byte[] peerSignature)
        {
            if (peerUkm == null || peerUkm.Length != UkmSize || peerSignature == null)
                return false;

            byte[] transcript = Transcript(peerId, peerEph, ownId, ownEph, peerUkm);
            if (!signature.Verify(transcript, peerSignature))
                return false;

            PeerUkm = (byte[])peerUkm.Clone();
            CombinedUkm = Combine(ownId, ownEph, OwnUkm, peerId, peerEph, PeerUkm);
            CanonicalContext = BuildContext(ownId, ownEph, OwnUkm, peerId, peerEph, PeerUkm);
            return CombinedUkm != null && CanonicalContext != null;
        }

        public void BindSharedSecret(byte[] kek)
        {
            if (kek == null || CanonicalContext == null)
                throw new InvalidOperationException("Контекст сеанса ещё не согласован.");

            byte[] raw = GostR501113.Kdf256(kek, SasLabel, CanonicalContext);
            var sb = new StringBuilder(23);
            for (int i = 0; i < 8; i++)
            {
                if (i > 0)
                    sb.Append(' ');
                sb.Append(raw[i].ToString("X2"));
            }

            SafetyNumber = sb.ToString();
        }

        public string TrustText()
        {
            return "Код аутентификации сеанса: " + SafetyNumber
                + ". Сверьте его с собеседником вне чата. "
                + "Сервер только передаёт открытые ключи и не является доверенной стороной. "
                + "Если он подменит их своими, у каждой стороны будет отдельный сеанс с сервером, и сервер сможет читать трафик. "
                + "Код выработан из общего секрета VKO по Р 50.1.113—2016 и совпадает только когда этот секрет один и тот же.";
        }

        public byte[] ConfirmationTag(byte[] macKey)
        {
            if (macKey == null || CanonicalContext == null)
                throw new InvalidOperationException("Ключ подтверждения ещё не выработан.");

            return GostR501113.Hmac256(macKey, Concat(ConfirmLabel, CanonicalContext));
        }

        public bool VerifyConfirmation(byte[] macKey, byte[] tag)
        {
            if (macKey == null || tag == null || tag.Length != 32 || CanonicalContext == null)
                return false;

            return GostR501113.FixedEquals(ConfirmationTag(macKey), tag);
        }

        private static byte[] BuildContext(byte[] idA, byte[] ephA, byte[] ukmA, byte[] idB, byte[] ephB, byte[] ukmB)
        {
            if (Rank(idA, ephA, ukmA, idB, ephB, ukmB) > 0)
                return BuildContext(idB, ephB, ukmB, idA, ephA, ukmA);

            return Concat(
                ContextLabel,
                Prefix(idA), Prefix(ephA), Prefix(ukmA),
                Prefix(idB), Prefix(ephB), Prefix(ukmB));
        }

        private static byte[] Combine(byte[] idA, byte[] ephA, byte[] ukmA, byte[] idB, byte[] ephB, byte[] ukmB)
        {
            if (Rank(idA, ephA, ukmA, idB, ephB, ukmB) > 0)
                return Concat(ukmB, ukmA);
            return Concat(ukmA, ukmB);
        }

        private static byte[] Transcript(byte[] idSelf, byte[] ephSelf, byte[] idPeer, byte[] ephPeer, byte[] ukm)
        {
            return Concat(Label, Prefix(idSelf), Prefix(ephSelf), Prefix(idPeer), Prefix(ephPeer), Prefix(ukm));
        }

        private static int Rank(byte[] idA, byte[] ephA, byte[] ukmA, byte[] idB, byte[] ephB, byte[] ukmB)
        {
            int cmp = Compare(idA, idB);
            if (cmp != 0)
                return cmp;
            cmp = Compare(ephA, ephB);
            if (cmp != 0)
                return cmp;
            return Compare(ukmA, ukmB);
        }

        private static byte[] Prefix(byte[] data)
        {
            data ??= Array.Empty<byte>();
            if (data.Length > 65535)
                throw new ArgumentException("Слишком длинное поле рукопожатия.");

            var result = new byte[2 + data.Length];
            result[0] = (byte)(data.Length >> 8);
            result[1] = (byte)data.Length;
            Buffer.BlockCopy(data, 0, result, 2, data.Length);
            return result;
        }

        private static byte[] Concat(params byte[][] parts)
        {
            int length = 0;
            foreach (byte[] part in parts)
                length += part.Length;

            var result = new byte[length];
            int offset = 0;
            foreach (byte[] part in parts)
            {
                Buffer.BlockCopy(part, 0, result, offset, part.Length);
                offset += part.Length;
            }

            return result;
        }

        private static int Compare(byte[] a, byte[] b)
        {
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
            {
                int d = a[i].CompareTo(b[i]);
                if (d != 0)
                    return d;
            }

            return a.Length.CompareTo(b.Length);
        }
    }

    /// <summary>
    /// Два прохода рукопожатия. Подтверждение может прийти раньше, чем свой расчёт ключей.
    /// </summary>
    public sealed class SessionEstablishment
    {
        private byte[] _pendingTag;
        private int _pendingPeerId;
        private bool _hasPending;

        public SessionHandshake Handshake { get; } = new SessionHandshake();
        public byte[] SharedSecret { get; private set; }
        public byte[] EncryptionKey { get; private set; }
        public byte[] MacKey { get; private set; }
        public bool IsEstablished { get; private set; }

        public byte[] CreateOffer(GostSignature signature, byte[] ownId, byte[] ownEph, byte[] peerId, byte[] peerEph)
        {
            return Handshake.CreateOffer(signature, ownId, ownEph, peerId, peerEph);
        }

        public bool AcceptAndDerive(
            GostSignature signature,
            byte[] ownId,
            byte[] ownEph,
            byte[] peerId,
            byte[] peerEph,
            byte[] peerUkm,
            byte[] peerSignature,
            Func<byte[], byte[], byte[]> agree)
        {
            if (MacKey != null)
                return true;
            if (agree == null)
                throw new ArgumentNullException(nameof(agree));
            if (!Handshake.AcceptPeer(signature, ownId, ownEph, peerId, peerEph, peerUkm, peerSignature))
                return false;

            SharedSecret = agree(peerEph, Handshake.CombinedUkm);
            GostR501113.DeriveSessionKeys(SharedSecret, Handshake.CanonicalContext, out byte[] encryptionKey, out byte[] macKey);
            EncryptionKey = encryptionKey;
            MacKey = macKey;
            Handshake.BindSharedSecret(SharedSecret);
            return true;
        }

        public byte[] CreateConfirmation()
        {
            return Handshake.ConfirmationTag(MacKey);
        }

        public bool ConsiderConfirmation(byte[] tag, int peerId, out bool established)
        {
            if (IsEstablished)
            {
                established = true;
                return true;
            }

            if (MacKey == null)
            {
                _pendingTag = tag ?? Array.Empty<byte>();
                _pendingPeerId = peerId;
                _hasPending = true;
                established = false;
                return false;
            }

            established = IsEstablished = Handshake.VerifyConfirmation(MacKey, tag);
            return true;
        }

        public bool ConsiderPending(out bool established, out int peerId)
        {
            peerId = _pendingPeerId;
            if (!_hasPending)
            {
                established = false;
                return false;
            }

            _hasPending = false;
            byte[] tag = _pendingTag;
            _pendingTag = null;
            return ConsiderConfirmation(tag, peerId, out established);
        }
    }
}
