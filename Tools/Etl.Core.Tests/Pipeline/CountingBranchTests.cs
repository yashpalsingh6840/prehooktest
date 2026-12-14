using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Pipeline;

public class CountingBranchTests
{
    private sealed class Rows(int count) : IRowSource<int>
    {
        public string Name => "Rows";

        public async IAsyncEnumerable<int> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            for (var i = 0; i < count; i++) { yield return i; await Task.Yield(); }
        }
    }

    [Fact]
    public async Task CountingBranch_WritesTheRowCountVariable_OnFlush()
    {
        var variables = new PackageVariables();
        var branch = new CountingBranch<int>(new DiscardBranch<int>("dead"), variables, "User::N");
        var ctx = new RowContext(1, DateTime.UtcNow, "t");
        for (var i = 0; i < 7; i++) branch.Add(i, in ctx);

        await branch.FlushAsync(null!, CancellationToken.None);

        Assert.Equal(7, variables.Get<int>("User::N"));
    }

    [Fact]
    public async Task DrainStep_ReadsEverythingAndDiscardsIt()
    {
        var step = new DrainStep<int>("drain", new Rows(5), NullLogger<DrainStep<int>>.Instance);

        var result = await step.RunAsync(null!, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "p", DateTime.Now), CancellationToken.None);

        Assert.Equal(5, result.RowsRead);
        Assert.Equal(0, result.RowsWritten);
    }
}
