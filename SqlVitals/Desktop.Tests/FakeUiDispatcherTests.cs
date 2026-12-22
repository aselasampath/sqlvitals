using SqlVitals.Desktop.Tests.Fakes;

namespace SqlVitals.Desktop.Tests;

public class FakeUiDispatcherTests
{
    // Real timers post to it from the thread pool: a plain queue broke, which ended the whole test run.
    [Fact]
    public void Post_TakesActionsFromManyThreadsAtOnce()
    {
        var ui  = new FakeUiDispatcher();
        var ran = 0;

        Parallel.For(0, 100_000, _ => ui.Post(() => ran++));

        Assert.Equal(100_000, ui.Pending);
        ui.RunPosted();
        Assert.Equal(100_000, ran);
    }
}
