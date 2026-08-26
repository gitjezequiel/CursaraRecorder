namespace CursaraRecorder.Models;

public class CaptureRegion
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public bool IsValid => Width >= 4 && Height >= 4;

    // H.264 requires even dimensions
    public int EncodingWidth => Width % 2 == 0 ? Width : Width - 1;
    public int EncodingHeight => Height % 2 == 0 ? Height : Height - 1;

    public override string ToString() => $"{Width}x{Height}  @  ({X}, {Y})";
}
