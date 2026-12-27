using Grayjay.Cli.Host;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// The rule that decides whether the browser is started behind the wrapper that keeps
/// hardened_malloc out of it.
/// </summary>
public class MallocExemptionTests
{
    [Fact]
    public void ExemptsWhenHardenedMallocIsPreloaded()
    {
        Assert.True(MallocExemption.ShouldExempt("libhardened_malloc.so libno_rlimit_as.so\n"));
    }

    [Fact]
    public void DoesNotExemptOnAnEmptyOrMissingPreload()
    {
        Assert.False(MallocExemption.ShouldExempt(null));
        Assert.False(MallocExemption.ShouldExempt(""));
        Assert.False(MallocExemption.ShouldExempt("\n"));
    }

    [Fact]
    public void DoesNotExemptOnTheOtherPreloadEntriesAlone()
    {
        Assert.False(MallocExemption.ShouldExempt("libno_rlimit_as.so\n"));
    }
}
