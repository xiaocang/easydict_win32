using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

public class ForegroundProcessNameCacheTests
{
    [Fact]
    public void Get_ReusesNameForSameWindowAndProcessUntilInvalidated()
    {
        var resolutions = 0;
        var cache = new ForegroundProcessNameCache(_ =>
        {
            resolutions++;
            return $"process-{resolutions}";
        });

        cache.Get(new IntPtr(10), 42).Should().Be("process-1");
        cache.Get(new IntPtr(10), 42).Should().Be("process-1");
        cache.Get(new IntPtr(11), 42).Should().Be("process-2");
        cache.Invalidate();
        cache.Get(new IntPtr(11), 42).Should().Be("process-3");
        resolutions.Should().Be(3);
    }

    [Fact]
    public void Get_DoesNotCacheFailedResolutionAndRetriesSameWindowAndProcess()
    {
        var resolutions = 0;
        var cache = new ForegroundProcessNameCache(_ =>
        {
            resolutions++;
            return resolutions == 1 ? null : "recovered-process";
        });

        cache.Get(new IntPtr(10), 42).Should().BeNull();
        cache.Get(new IntPtr(10), 42).Should().Be("recovered-process");
        cache.Get(new IntPtr(10), 42).Should().Be("recovered-process");
        resolutions.Should().Be(2);
    }

    [Fact]
    public void Get_RejectsEmptyWindowOrProcessIdWithoutResolving()
    {
        var cache = new ForegroundProcessNameCache(_ => throw new InvalidOperationException("Must not resolve."));

        cache.Get(IntPtr.Zero, 42).Should().BeNull();
        cache.Get(new IntPtr(10), 0).Should().BeNull();
    }
}
