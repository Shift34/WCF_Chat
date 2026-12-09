using System.IO;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace ChatClient.Cross.Video
{
    public static class JpegBitmapHelper
    {
        public static Bitmap FromJpeg(byte[] jpeg)
        {
            if (jpeg == null || jpeg.Length == 0)
                return null;

            using var ms = new MemoryStream(jpeg);
            return new Bitmap(ms);
        }
    }
}