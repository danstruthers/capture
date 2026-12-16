namespace Capture.Video;

internal sealed record DecodedPicture(int Width, int Height, byte[] Bgra);
