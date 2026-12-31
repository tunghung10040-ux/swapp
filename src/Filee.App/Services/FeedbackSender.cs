// Builds the feedback payload and posts it to the Google Apps Script endpoint. Images are written as Base64 straight
// into the request buffer (no Base64 strings stay in memory), and the buffer is cleared once it is sent.

using System.Buffers;
using System.Net.Http.Headers;
using System.Text.Json;
using SkiaSharp;

namespace Filee.App.Services;

internal sealed record FeedbackImage(string Name, string MimeType, byte[] Data);

internal sealed record Feedback(
    string Language, int Rating,
    bool IsBug, string BugDescription, IReadOnlyList<FeedbackImage> BugImages,
    bool IsFeature, string FeatureDescription, IReadOnlyList<FeedbackImage> FeatureImages,
    string AdditionalNote, string ContactInfo);

internal static class FeedbackSender
{
    private const string Endpoint =
        "https://script.google.com/macros/s/AKfycbwmMsvektBirvHA92BqSWOo1JIjXlEXauT6l1vTVBHwtIvEnBY_3yz0BkDjb8g88-uE/exec";

    private const long MaxFileBytes = 20 * 1024 * 1024;
    private const int KeepAsIsBytes = 200 * 1024;
    private const int MaxSide = 1280;

    /// <summary>Reads a picture, shrinking a large one to a JPEG. Null when it can't be read.</summary>
    public static FeedbackImage? LoadImage(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is 0 or > MaxFileBytes)
                return null;
            var bytes = File.ReadAllBytes(path);
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0
                || (long)codec.Info.Width * codec.Info.Height > 60_000_000)
                return null;
            var mime = codec.EncodedFormat switch
            {
                SKEncodedImageFormat.Png => "image/png",
                SKEncodedImageFormat.Jpeg => "image/jpeg",
                _ => null,
            };
            var (width, height) = (codec.Info.Width, codec.Info.Height);
            if (mime is not null && bytes.Length <= KeepAsIsBytes && Math.Max(width, height) <= MaxSide
                && codec.EncodedOrigin == SKEncodedOrigin.TopLeft)
                return new FeedbackImage(file.Name, mime, bytes);

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var decoded = new SKBitmap(info);
            if (codec.GetPixels(info, decoded.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                return null;
            var origin = codec.EncodedOrigin;
            var turned = origin >= SKEncodedOrigin.LeftTop;
            var scale = Math.Min(1f, (float)MaxSide / Math.Max(width, height));
            using var output = new SKBitmap(new SKImageInfo(
                Math.Max(1, (int)((turned ? height : width) * scale)),
                Math.Max(1, (int)((turned ? width : height) * scale)),
                SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(output))
            using (var source = SKImage.FromBitmap(decoded))
            {
                canvas.Clear(SKColors.White); // JPEG has no transparency
                canvas.Scale(scale);
                var upright = HistoryThumbnails.Upright(origin, width, height);
                canvas.Concat(in upright);
                canvas.DrawImage(source, SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            }
            using var jpeg = output.Encode(SKEncodedImageFormat.Jpeg, 75);
            return jpeg is null ? null : new FeedbackImage(file.Name, "image/jpeg", jpeg.ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static async Task<bool> SendAsync(Feedback feedback, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>();
        try
        {
            Write(buffer, feedback);
            // Apps Script has run doPost by the time it answers with a redirect to the script's output, so that
            // second request (another second or so) isn't needed.
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
            using var content = new ReadOnlyMemoryContent(buffer.WrittenMemory);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            using var response = await http.PostAsync(Endpoint, content, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is System.Net.HttpStatusCode.Found)
                return response.Headers.Location?.Host == "script.googleusercontent.com"; // else: a sign-in page
            // An HTML page instead of the script's answer is an error page.
            return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType != "text/html";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return false;
        }
        finally
        {
            buffer.Clear(); // zeroes the request, pictures included
        }
    }

    private static void Write(IBufferWriter<byte> buffer, Feedback feedback)
    {
        using var json = new Utf8JsonWriter(buffer);
        json.WriteStartObject();
        json.WriteString("app_name", "Swapp");
        json.WriteString("app_version", UpdateService.CurrentVersion);
        json.WriteString("language", feedback.Language);
        json.WriteNumber("rating", feedback.Rating);
        json.WriteBoolean("is_bug", feedback.IsBug);
        json.WriteString("bug_description", feedback.BugDescription);
        Images("bug_images", feedback.BugImages);
        json.WriteBoolean("is_feature", feedback.IsFeature);
        json.WriteString("feature_description", feedback.FeatureDescription);
        Images("feature_images", feedback.FeatureImages);
        json.WriteString("additional_note", feedback.AdditionalNote);
        json.WriteString("contact_info", feedback.ContactInfo);
        json.WriteEndObject();

        void Images(string name, IReadOnlyList<FeedbackImage> images)
        {
            json.WriteStartArray(name);
            foreach (var image in images)
            {
                json.WriteStartObject();
                json.WriteString("mimeType", image.MimeType);
                json.WriteBase64String("data", image.Data);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
    }
}
