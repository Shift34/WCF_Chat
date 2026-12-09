using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace ChatClient.Cross
{
    internal static class JpegFrames
    {
        public static void Set(byte[] jpeg, Image image, Control avatar, ref Bitmap current)
        {
            if (jpeg == null || jpeg.Length == 0)
                return;

            using var stream = new MemoryStream(jpeg);
            var bitmap = new Bitmap(stream);
            current?.Dispose();
            current = bitmap;
            image.Source = bitmap;
            image.IsVisible = true;
            if (avatar != null)
                avatar.IsVisible = false;
        }

        public static void Clear(Image image, Control avatar, ref Bitmap current)
        {
            image.Source = null;
            image.IsVisible = false;
            if (avatar != null)
                avatar.IsVisible = true;
            current?.Dispose();
            current = null;
        }
    }
}
