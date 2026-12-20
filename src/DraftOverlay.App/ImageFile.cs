using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DraftOverlay.Core.Imaging;

namespace DraftOverlay.App;

internal static class ImageFile
{
    /// <summary>Decodes a Scryfall JPEG or PNG with the decoder built into Windows. Safe to call from any thread.</summary>
    public static (GrayImage Luma, Chroma? Chroma) Decode(byte[] file)
    {
        try
        {
            using var stream = new MemoryStream(file);
            var picture = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var bgra = new FormatConvertedBitmap(picture, PixelFormats.Bgra32, null, 0);
            int stride = bgra.PixelWidth * 4;
            var pixels = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(Int32Rect.Empty, pixels, stride, 0);
            var (luma, chroma) = GrayImage.FromBgraWithChroma(pixels, bgra.PixelWidth, bgra.PixelHeight, stride, 1);
            return (luma, chroma);
        }
        catch (Exception e) when (e is FileFormatException or ArgumentException or OverflowException or NotSupportedException
                                       or System.Runtime.InteropServices.COMException)
        {
            throw new InvalidDataException("The picture is damaged.", e);
        }
    }
}
