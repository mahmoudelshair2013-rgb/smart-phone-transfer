using System.Diagnostics;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Testing;
using Xunit.Abstractions;

namespace FamilySafeTransfer.Domain.Tests;

public sealed class LargePlanAcceptanceTests(ITestOutputHelper output)
{
    [OptInFact(AcceptanceSwitches.Scale, false)]
    [Trait("Evidence", "SyntheticPlanOnly")]
    public void OptInOneMillionEntryPlan_HasExactCountsBytesAndStableReadonlyView()
    {
        const int count = 1_000_000;
        Stopwatch clock = Stopwatch.StartNew();
        IEnumerable<TransferEntry> Entries()
        {
            for (int i = 0; i < count; i++)
            {
                string relative = $"synthetic/{i:D7}.bin";
                yield return new TransferEntry("/storage/emulated/0/" + relative,
                    WindowsPathPolicy.ValidateRelativePath(relative), TransferEntryKind.File, i % 4096);
            }
        }
        TransferPlan plan = TransferPlan.Create(JobId.New(), TransferDirection.AndroidToWindows,
            OperationMode.Copy, VerificationPolicy.StrictSha256, TestData.AndroidEndpoint,
            TestData.WindowsEndpoint, TestData.StrictCapabilities, Entries());

        Assert.Equal(count, plan.Entries.Count);
        Assert.Same(plan.Entries, plan.Entries);
        long expectedBytes = Enumerable.Range(0, count).Sum(static i => (long)(i % 4096));
        Assert.Equal(expectedBytes, plan.TotalBytes);
        Assert.Equal(64, plan.Digest.Length);
        output.WriteLine($"MILLION_ENTRY_PLAN_COUNT={plan.Entries.Count}");
        output.WriteLine($"MILLION_ENTRY_PLAN_BYTES={plan.TotalBytes}");
        output.WriteLine($"MILLION_ENTRY_PLAN_ELAPSED_MS={clock.ElapsedMilliseconds}");
        output.WriteLine($"PROCESS_WORKING_SET_MIB={Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024)}");
        output.WriteLine("SCOPE=synthetic immutable plan construction only; not a million-file USB benchmark.");
    }
}
