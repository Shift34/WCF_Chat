using Org.BouncyCastle.Asn1.CryptoPro;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using System;

namespace ChatClient.Protocol_Signal
{
    public class GostSignature
    {
        private readonly AsymmetricCipherKeyPair _keyPair;
        private ECPublicKeyParameters _peerPublicKey;
        private readonly ECDomainParameters _domain;

        public GostSignature()
        {
            var ecSpec = ECGost3410NamedCurves.GetByName("Tc26-Gost-3410-12-512-paramSetA");
            _domain = new ECDomainParameters(ecSpec.Curve, ecSpec.G, ecSpec.N, ecSpec.H);
            var gen = new ECKeyPairGenerator();
            gen.Init(new ECKeyGenerationParameters(_domain, new SecureRandom()));
            _keyPair = gen.GenerateKeyPair();
        }

        private GostSignature(byte[] scalar)
        {
            var ecSpec = ECGost3410NamedCurves.GetByName("Tc26-Gost-3410-12-512-paramSetA");
            _domain = new ECDomainParameters(ecSpec.Curve, ecSpec.G, ecSpec.N, ecSpec.H);
            var d = new Org.BouncyCastle.Math.BigInteger(1, scalar);
            var q = _domain.G.Multiply(d).Normalize();
            var pub = new ECPublicKeyParameters(q, _domain);
            var priv = new ECPrivateKeyParameters(d, _domain);
            _keyPair = new AsymmetricCipherKeyPair(pub, priv);
        }

        public byte[] GetPublicKey()
        {
            var pub = (ECPublicKeyParameters)_keyPair.Public;
            return pub.Q.GetEncoded(false);
        }

        public byte[] ExportPrivateScalar()
        {
            var d = ((ECPrivateKeyParameters)_keyPair.Private).D.ToByteArrayUnsigned();
            if (d.Length == 64)
                return d;
            if (d.Length > 64)
            {
                var trimmed = new byte[64];
                Buffer.BlockCopy(d, d.Length - 64, trimmed, 0, 64);
                return trimmed;
            }

            var padded = new byte[64];
            Buffer.BlockCopy(d, 0, padded, 64 - d.Length, d.Length);
            return padded;
        }

        public static GostSignature FromPrivateScalar(byte[] scalar)
        {
            return new GostSignature(scalar);
        }

        public void SetPeerKey(byte[] publicKey)
        {
            var ecSpec = ECGost3410NamedCurves.GetByName("Tc26-Gost-3410-12-512-paramSetA");
            var q = ecSpec.Curve.DecodePoint(publicKey);
            _peerPublicKey = new ECPublicKeyParameters(q, _domain);
        }

        public byte[] Sign(byte[] message)
        {
            var signer = SignerUtilities.GetSigner("ECGOST3410-2012-512");
            signer.Init(true, _keyPair.Private);
            signer.BlockUpdate(message, 0, message.Length);
            return signer.GenerateSignature();
        }

        public bool Verify(byte[] message, byte[] signature)
        {
            if (_peerPublicKey == null)
                return false;

            try
            {
                var signer = SignerUtilities.GetSigner("ECGOST3410-2012-512");
                signer.Init(false, _peerPublicKey);
                signer.BlockUpdate(message, 0, message.Length);
                return signer.VerifySignature(signature);
            }
            catch
            {
                return false;
            }
        }
    }
}
