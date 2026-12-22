namespace Printly.Core.Tests;

public class JobFollowerTests
{
    private static async Task<List<string>> Follow(params QueueProgress?[] looks)
    {
        var said = new List<string>();
        int i = 0;
        var follower = new JobFollower { Interval = TimeSpan.FromMilliseconds(20), ProblemAfter = TimeSpan.FromMilliseconds(50), WaitingAfter = TimeSpan.FromMilliseconds(120) };
        await follower.FollowAsync(_ => Task.FromResult(looks[Math.Min(i++, looks.Length - 1)]), said.Add, default).WaitAsync(TimeSpan.FromSeconds(10));
        return said;
    }

    private static QueueProgress?[] Times(int n, QueueProgress p) => Enumerable.Repeat<QueueProgress?>(p, n).ToArray();

    [Fact]
    public async Task SaysWhenAJobIsStuckAndWhenItPrintsAfterAll() =>
        Assert.Equal(["Not printed yet: The printer is out of paper", "Printed"],
            await Follow([.. Times(8, new(Problem: "The printer is out of paper")), new(Printed: true)]));

    [Fact]
    public async Task ShortTroubleIsNotReported() =>
        Assert.Equal(["Printed"], await Follow(new(Problem: "x"), new(), new(Waiting: true), new(), new(Printed: true)));

    [Fact]
    public async Task ALongWaitAndARemovedJobAreReported() =>
        Assert.Equal(["Not printed yet: it is still waiting in the print queue", "Removed from the print queue"],
            await Follow([.. Times(12, new(Waiting: true)), new(Removed: true)]));

    [Fact]
    public async Task StopsQuietlyWhenTheQueueCannotBeRead() => Assert.Empty(await Follow([null]));
}
