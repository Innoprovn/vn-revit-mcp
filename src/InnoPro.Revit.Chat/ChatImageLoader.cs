using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace InnoPro.Revit.Chat;

/// <summary>
/// Ảnh gửi kèm câu hỏi: lấy từ clipboard (ảnh chụp màn hình, Ctrl+V) hoặc từ tệp, thu nhỏ về cạnh dài tối đa
/// <see cref="MaxEdge"/> px (Claude/GPT không đọc chi tiết hơn mức này, ảnh to chỉ tốn token) rồi nén PNG, quá nặng thì JPEG.
/// </summary>
internal static class ChatImageLoader
{
    public const int MaxEdge = 1568;
    public const int MaxImagesPerMessage = 6;
    private const int MaxPngBytes = 3_500_000;

    public static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff"];

    public static bool IsImageFile(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Clipboard có ảnh hoặc có tệp ảnh (copy trong Explorer) không.</summary>
    public static bool ClipboardHasImage()
    {
        try
        {
            return Clipboard.ContainsImage() || Clipboard.ContainsData("PNG")
                   || (Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList().Cast<string>().Any(IsImageFile));
        }
        catch (System.Runtime.InteropServices.COMException) { return false; } // clipboard đang bị ứng dụng khác giữ
    }

    /// <summary>Các ảnh trong clipboard (rỗng nếu không có).</summary>
    public static List<ChatImage> FromClipboard()
    {
        var result = new List<ChatImage>();
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                foreach (var file in Clipboard.GetFileDropList().Cast<string>().Where(IsImageFile))
                    if (FromFile(file) is { } img) result.Add(img);
                if (result.Count > 0) return result;
            }
            // Công cụ chụp màn hình (Win+Shift+S, Snipping Tool) để sẵn định dạng PNG: giữ đúng màu, không lỗi kênh alpha.
            if (Clipboard.GetData("PNG") is MemoryStream png)
            {
                var decoder = BitmapDecoder.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                result.Add(Encode(decoder.Frames[0]));
                return result;
            }
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } bitmap)
            {
                // Ảnh DIB từ clipboard hay mang kênh alpha = 0 (WPF đọc thành ảnh trong suốt): bỏ alpha.
                result.Add(Encode(new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0)));
            }
        }
        catch (System.Runtime.InteropServices.COMException) { }
        return result;
    }

    public static ChatImage? FromFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return Encode(decoder.Frames[0]);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or FileFormatException)
        {
            return null;
        }
    }

    /// <summary>Thu nhỏ (nếu cần) và nén ảnh.</summary>
    public static ChatImage Encode(BitmapSource source)
    {
        var edge = Math.Max(source.PixelWidth, source.PixelHeight);
        if (edge > MaxEdge)
        {
            var scale = (double)MaxEdge / edge;
            source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }
        if (source.Format != PixelFormats.Bgr24 && source.Format != PixelFormats.Bgra32 && source.Format != PixelFormats.Pbgra32)
            source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        var png = Save(new PngBitmapEncoder(), source);
        if (png.Length <= MaxPngBytes) return new ChatImage(png, "image/png");

        // Ảnh chụp/ảnh render nhiều màu: JPEG nhẹ hơn nhiều mà AI vẫn đọc tốt.
        var jpeg = Save(new JpegBitmapEncoder { QualityLevel = 85 }, new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0));
        return new ChatImage(jpeg, "image/jpeg");
    }

    /// <summary>Ảnh xem trước để hiện trong khung chat.</summary>
    public static BitmapImage Preview(ChatImage image, int height)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource = new MemoryStream(image.Data);
        bmp.DecodePixelHeight = height * 2; // nét trên màn hình 150–200 %
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static byte[] Save(BitmapEncoder encoder, BitmapSource source)
    {
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
