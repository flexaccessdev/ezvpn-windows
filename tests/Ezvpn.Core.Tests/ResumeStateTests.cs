using Ezvpn.Core;
using Xunit;

namespace Ezvpn.Core.Tests;

public sealed class ResumeStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ezvpn-resume-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RemembersUntilThatProfileIsForgotten(bool onDisk)
    {
        var state = new ResumeState(onDisk ? Path.Combine(_dir, "resume") : null);
        Assert.Null(state.Load());

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        state.Remember(first);
        Assert.Equal(first, state.Load());
        // Another profile connected: it is the one remembered now.
        state.Remember(second);
        Assert.Equal(second, state.Load());
        // Forgetting a profile that is not the remembered one changes nothing.
        state.Forget(first);
        Assert.Equal(second, state.Load());
        state.Forget(second);
        Assert.Null(state.Load());
    }

    [Fact]
    public void SurvivesANewInstanceAndIgnoresAnUnreadableFile()
    {
        var path = Path.Combine(_dir, "resume");
        var id = Guid.NewGuid();
        new ResumeState(path).Remember(id);
        Assert.Equal(id, new ResumeState(path).Load());

        File.WriteAllText(path, "not a guid");
        Assert.Null(new ResumeState(path).Load());
    }

    [Fact]
    public void AForgetThatCannotDeleteTheFileStillCountsForThisRun()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // an open file blocks a delete only on Windows
        }
        var path = Path.Combine(_dir, "resume");
        var state = new ResumeState(path);
        var id = Guid.NewGuid();
        state.Remember(id);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => state.Forget(id));
        }
        Assert.Null(state.Load());
        // The file is still there for the next run.
        Assert.Equal(id, new ResumeState(path).Load());
    }
}
