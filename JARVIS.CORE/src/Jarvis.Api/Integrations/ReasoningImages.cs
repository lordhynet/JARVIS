using System.Buffers.Binary;
using System.Security.Cryptography;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Integrations;

/// <summary>
/// ADR 0051 §2: what an image on a reasoning task may be. A PNG declared as image/png, 33 bytes to 1 MB, whose first chunk is a
/// 13-byte IHDR giving a width and height of 1 to 1,024 pixels. Nothing beyond that header is decoded. Failures are 400 and say
/// nothing about the image's content.
/// </summary>
public static class ReasoningImages
{
    public const string Png = "image/png";
    public const int MinimumBytes = 33, MaximumBytes = 1_048_576, MaximumSide = 1_024, MaximumPerTask = 1;
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The image's width and height, or 400 when it isn't an acceptable PNG.</summary>
    public static (int Width, int Height) Validate(ReasoningImage? image)
    {
        Guard.Require(image is not null && image.MediaType == Png, 400, "An image must be a PNG.");
        var data = image!.Data;
        Guard.Require(data is not null && data.Length is >= MinimumBytes and <= MaximumBytes, 400, "An image must be a PNG of at most 1 MB.");
        Guard.Require(data.AsSpan(0, 8).SequenceEqual(Signature), 400, "An image must be a PNG.");
        Guard.Require(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8, 4)) == 13 && data.AsSpan(12, 4).SequenceEqual("IHDR"u8), 400, "An image must be a PNG.");
        var width = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4)); var height = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4));
        Guard.Require(width is >= 1 and <= MaximumSide && height is >= 1 and <= MaximumSide, 400, "An image must be at most 1,024 by 1,024 pixels.");
        return ((int)width, (int)height);
    }

    /// <summary>The image's SHA-256 as lower-case hex: what a task's fingerprint carries instead of its bytes (ADR 0051 §1).</summary>
    public static string Sha256(ReasoningImage image) => Convert.ToHexString(SHA256.HashData(image.Data)).ToLowerInvariant();

    /// <summary>
    /// ADR 0051 §2 and §4: an adapter builds its payload with this placeholder where the image goes, so the size cap, the reservation
    /// check and the fingerprint all measure text only. The image is put in only when the HTTP body is built, and only into a JSON
    /// string value that is exactly the placeholder (one, or the request is refused).
    /// </summary>
    public static string Placeholder(Guid operationId) => $"jarvis-image:{operationId:N}";

    public static string Insert(string textJson, Guid operationId, string replacement)
    {
        var quoted = "\"" + Placeholder(operationId) + "\"";
        Guard.Require(textJson.Split(quoted).Length == 2, 400, "The request text can't be sent with an image.");
        return textJson.Replace(quoted, "\"" + replacement + "\"", StringComparison.Ordinal);
    }
}
