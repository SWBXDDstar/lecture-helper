using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Globalization;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace ScreenCapture.Services;

/// <summary>
/// 윈도우에 들어 있는 글자 인식(OCR)으로 그림 속 글자를 읽는다. 따로 설치하거나 인터넷에 보내는 것이 없다.
/// 한국어 인식 팩으로 읽으면 영어와 숫자도 함께 읽힌다.
/// </summary>
internal static class OcrReader
{
    // 화면 글자는 작아서 그대로는 틀리기 쉽다. 작은 영역은 두 배로 키워서 읽는다.
    private const int UpscaleBelowPixels = 2_000_000;

    public static async Task<string> ReadAsync(BitmapSource image)
    {
        var engine = OcrEngine.TryCreateFromLanguage(new Language("ko"))
                     ?? OcrEngine.TryCreateFromUserProfileLanguages()
                     ?? throw new InvalidOperationException(
                         "글자 인식 언어가 없습니다. 윈도우 설정 > 시간 및 언어 > 언어 및 지역에서 한국어를 설치하세요.");

        image = PrepareImage(image, (int)OcrEngine.MaxImageDimension);

        using var png = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(png);

        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(png.ToArray().AsBuffer());
        stream.Seek(0);

        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);

        var result = await engine.RecognizeAsync(bitmap);

        var lines = new string[result.Lines.Count];
        for (int i = 0; i < lines.Length; i++) lines[i] = result.Lines[i].Text;
        return string.Join(Environment.NewLine, lines).Trim();
    }

    private static BitmapSource PrepareImage(BitmapSource image, int maxDimension)
    {
        long area = (long)image.PixelWidth * image.PixelHeight;
        bool fits = image.PixelWidth * 2 <= maxDimension && image.PixelHeight * 2 <= maxDimension;

        if (area < UpscaleBelowPixels && fits)
        {
            var scaled = new TransformedBitmap(image, new ScaleTransform(2, 2));
            scaled.Freeze();
            return scaled;
        }

        // 엔진이 받을 수 있는 최대 크기를 넘으면 줄인다.
        int longest = Math.Max(image.PixelWidth, image.PixelHeight);
        if (longest > maxDimension)
        {
            double factor = (double)maxDimension / longest;
            var shrunk = new TransformedBitmap(image, new ScaleTransform(factor, factor));
            shrunk.Freeze();
            return shrunk;
        }

        return image;
    }
}
