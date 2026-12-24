using Canopy.Compiler.Rules;

namespace CanopyTests;

public class FrameTests
{
    [Fact]
    public void What_is_stored_of_the_frames_is_what_the_rules_read_today()
    {
        var stored = Frames.Stored();
        Assert.True(stored.Length > 0 && Frames.Unpacked(stored).AsSpan().SequenceEqual(Frames.Unpacked(Frames.Write())),
            "Canopy.Compiler/Rules/Frames.bin is not what the frames and the rules that read them say. Run tools/build-itself.ps1 and build again.");
    }
}
