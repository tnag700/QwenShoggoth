using Shoggoth.Infrastructure.Builds;

namespace Shoggoth.Core.Tests;

public sealed class CrystalFallFramesTests
{
    // Только синтетика. Ни окна, ни исполняемые файлы не нужны.
    private static void Fill(int[] canvas, int x, int y, int width, int height, int color)
    {
        for (int line = y; line < y + height; ++line) Array.Fill(canvas, color, line * 256 + x, width);
    }

    private static int[] Frame(int x = 4, int y = 0, bool paused = false,
        int secondX = 0, int secondY = 1, int first = 0xc42267, int second = 0x37b545)
    {
        var canvas = new int[256 * 320];
        Array.Fill(canvas, 0x111425);
        for (int r = 0; r < 16; ++r)
        for (int c = 0; c < 8; ++c)
            Fill(canvas, 65 + c * 16, 49 + r * 16, 14, 14, 0x35384a);
        Fill(canvas, 12, 12, 102, 10, 0xe7d295);
        Fill(canvas, 205, 38, 22, 32, 0x5e9be8);
        Fill(canvas, 67 + x * 16, 51 + y * 16, 10, 10, first);
        Fill(canvas, 67 + (x + secondX) * 16, 51 + (y + secondY) * 16, 10, 10, second);
        if (paused)
        {
            Fill(canvas, 76, 158, 98, 36, 0x34304c);
            Fill(canvas, 90, 164, 64, 10, 0xffc33e);
        }
        return canvas;
    }

    private static int[] Sequence(string label, int poll, int tint = 0) => label switch
    {
        "play" => Frame(),
        "pause" or "hold" => Frame(paused: true),
        "resume" => Frame(),
        "left" => Frame(3, 1, first: 0xc42267 + tint),
        "right" => Frame(4, 1),
        _ => Frame(4, 1 + Math.Min(poll, 2)),
    };

    private static string Run(Func<string, int, int[]> get)
    {
        var polls = 0;
        var delay = 0;
        var keys = new List<int>();
        var report = CrystalFallFrames.Verify(label =>
        {
            if (label.StartsWith("fall", StringComparison.Ordinal)) ++polls;
            Assert.InRange(polls, 0, 24);
            return get(label, polls);
        }, keys.Add, ms => delay += ms, _ => { });
        Assert.Equal([0x50, 0x50, 0x25, 0x27], keys);
        Assert.InRange(delay, 1300, 5500);
        return report;
    }

    [Fact]
    public void AllowsDescentWhileMovingAndCosmeticColorChanges() =>
        Assert.Contains("падени", Run((label, poll) => Sequence(label, poll, 5)), StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData("play")]
    [InlineData("pause")]
    [InlineData("hold")]
    [InlineData("resume")]
    [InlineData("left")]
    [InlineData("right")]
    [InlineData("fall")]
    public void BlankingAnyCaptureIsNeverMovement(string missing)
    {
        Assert.Throws<InvalidOperationException>(() => Run((label, poll) =>
            label.StartsWith(missing, StringComparison.Ordinal) ? new int[256 * 320] : Sequence(label, poll)));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("sparse colors")]
    [InlineData("missing grid")]
    public void RejectsDegenerateImages(string problem)
    {
        Assert.Throws<InvalidOperationException>(() => Run((label, poll) =>
        {
            if (label != "right") return Sequence(label, poll);
            if (problem == "truncated") return new int[320 * 256 - 1];
            if (problem == "sparse colors")
            {
                var sparse = new int[320 * 256];
                for (int i = 0; i < 10; ++i) sparse[i] = i * 0x111111;
                return sparse;
            }
            var image = Frame(y: 1);
            Fill(image, 64, 48, 128, 256, 0x25282b);
            Fill(image, 131, 67, 10, 10, 0xc42267);
            Fill(image, 131, 83, 10, 10, 0x37b545);
            return image;
        }));
    }

    [Fact]
    public void EmptyPauseAndEmptyLeftCannotFakeSuccess()
    {
        Assert.Throws<InvalidOperationException>(() => Run((label, _) =>
            label is "pause" or "hold" or "left" ? new int[256 * 320] : Frame()));
    }

    [Theory]
    [InlineData("static")]
    [InlineData("wrong direction")]
    [InlineData("two columns")]
    [InlineData("only gravity")]
    [InlineData("one crystal")]
    [InlineData("split pair")]
    [InlineData("return missed")]
    [InlineData("color swapped")]
    [InlineData("extra crystal")]
    [InlineData("only hud")]
    public void NeedsOneCellHorizontalRoundTrip(string fault)
    {
        Assert.Throws<InvalidOperationException>(() => Run((label, poll) =>
        {
            if (label == "right" && fault == "return missed") return Frame(3, 1);
            if (label != "left") return Sequence(label, poll);
            var modified = fault == "extra crystal" ? Frame(3, 1) : Frame();
            Fill(modified, fault == "extra crystal" ? 70 : 12, fault == "extra crystal" ? 110 : 12, 10, 10, 0xc455a4);
            return fault switch
            {
                "wrong direction" => Frame(5),
                "two columns" => Frame(2),
                "only gravity" => Frame(4, 1),
                "one crystal" => Frame(3, secondY: 0),
                "split pair" => Frame(3, secondY: 2),
                "color swapped" => Frame(3, first: 0x37b545, second: 0xc42267),
                "extra crystal" or "only hud" => modified,
                _ => Frame(),
            };
        }));
    }

    [Theory]
    [InlineData("keeps falling")]
    [InlineData("no overlay")]
    [InlineData("banner remains")]
    [InlineData("unrelated animation")]
    [InlineData("changes hud only")]
    public void RequiresPauseAndResume(string fault)
    {
        Assert.Throws<InvalidOperationException>(() => Run((label, poll) =>
        {
            if (label == "hold" && fault == "keeps falling") return Frame(y: 1, paused: true);
            if (label == "resume" && fault == "banner remains") return Frame(paused: true);
            if (label == "hold" && fault == "unrelated animation")
            {
                var image = Frame();
                Fill(image, 68, 128, 120, 25, 0x01050f);
                return image;
            }
            if (label is "pause" or "hold" && fault is "no overlay" or "changes hud only")
            {
                var image = Frame();
                if (fault == "changes hud only") Fill(image, 0, 0, 48, 16, 0xff11aa);
                return image;
            }
            return Sequence(label, poll);
        }));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(-1, 0)]
    public void GravityMustCarryPairDownUnaided(int rows, int drift)
    {
        Assert.Throws<InvalidOperationException>(() => Run((label, poll) =>
            label.StartsWith("fall", StringComparison.Ordinal) ? Frame(4 + drift, 1 + rows) : Sequence(label, poll)));
    }
}
