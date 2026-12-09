using ChatClient.Protocol_Signal;
using System;
using System.IO;

namespace ChatClient.ProtocolSignal
{
    public static class IdentityStore
    {
        public static GostSignature LoadOrCreate()
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WCF_Chat",
                "identity.key");

            try
            {
                if (File.Exists(path))
                {
                    byte[] scalar = File.ReadAllBytes(path);
                    if (scalar != null && scalar.Length == 64)
                        return GostSignature.FromPrivateScalar(scalar);
                }
            }
            catch
            {
            }

            var created = new GostSignature();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, created.ExportPrivateScalar());
            }
            catch
            {
            }

            return created;
        }
    }
}
