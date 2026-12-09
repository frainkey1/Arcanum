namespace Arcanum.LocalServices;

public sealed record VisionImage(string Label, byte[] Jpeg);

public sealed partial class LlamaWorker
{
    public IAsyncEnumerable<string> StreamVisionAsync(string question, IReadOnlyList<VisionImage> images,
        CancellationToken cancellationToken)
    {
        if (!CanUseVision)
            throw new InvalidOperationException("Start the local model with a matching vision projector.");
        if (string.IsNullOrWhiteSpace(question) || question.Length > 8000)
            throw new ArgumentException("Enter a vision question of up to 8,000 characters.", nameof(question));
        if (images.Count is < 1 or > 3)
            throw new ArgumentException("Choose one image or up to three sampled video frames.", nameof(images));

        var content = new List<object> { new { type = "text", text = question } };
        foreach (var image in images)
        {
            if (image.Jpeg.Length is < 4 or > 2_000_000 ||
                image.Jpeg[0] != 0xff || image.Jpeg[1] != 0xd8 || image.Label.Length > 120)
                throw new InvalidDataException("The selected evidence could not be prepared as a bounded JPEG image.");
            content.Add(new { type = "text", text = image.Label });
            content.Add(new
            {
                type = "image_url",
                image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(image.Jpeg) }
            });
        }
        return StreamCompletionAsync([new { role = "user", content }], 1024, cancellationToken);
    }
}
