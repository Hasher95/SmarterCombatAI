using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using SmarterCombatAI.Brain;
using Xunit;
using Xunit.Abstractions;

namespace SmarterCombatAI.Tests.Brain
{
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class ForwardPassTimingCollection
    {
        public const string Name = "Forward pass timing, run alone";
    }

    /// <summary>
    /// The time of each forward pass over a fixture's decisions (mean, median, 95th percentile and worst)
    /// and the bytes the calls allocate, in a collection that runs after the parallel tests, alone.
    /// </summary>
    [Collection(ForwardPassTimingCollection.Name)]
    public sealed class ForwardPassTimingTests
    {
        private readonly ITestOutputHelper log;

        public ForwardPassTimingTests(ITestOutputHelper log)
        {
            this.log = log;
        }

        [Theory]
        [InlineData(ModelStore.Vanilla)]
        [InlineData(ModelStore.CombatExtended)]
        public void TimesEachForwardPass(string name)
        {
            ModelFolder model = ModelStore.Load(name);
            ParityFixture fixture = ParityFixture.Load(model);
            var inference = new ActorInference(model);
            foreach (FixtureDecision d in fixture.Decisions.Take(30))
            {
                inference.Decide(d.Features, d.TokenMask, d.ActionMask);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();

            var times = new List<double>(fixture.Decisions.Count);
            var watch = new Stopwatch();
            ActorOutput first = null;
            bool reused = true;
            foreach (FixtureDecision d in fixture.Decisions)
            {
                watch.Restart();
                ActorOutput output = inference.Decide(d.Features, d.TokenMask, d.ActionMask);
                watch.Stop();
                times.Add(watch.Elapsed.TotalMilliseconds);
                first = first ?? output;
                reused &= ReferenceEquals(first, output);
            }

            Assert.True(reused, "every call returns the one output object");

            // The calls alone, for the allocation count.
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < fixture.Decisions.Count; i++)
            {
                FixtureDecision d = fixture.Decisions[i];
                inference.Decide(d.Features, d.TokenMask, d.ActionMask);
            }

            long allocatedDuring = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            times.Sort();
            log.WriteLine("{0}: {1} forward passes on {2}: mean {3:F3} ms, median {4:F3} ms, 95th percentile {5:F3} ms, worst {6:F3} ms; "
                + "allocated by the calls {7} bytes", name, times.Count, RuntimeInformation.FrameworkDescription, times.Average(),
                times[times.Count / 2], times[(int)(times.Count * 0.95)], times[times.Count - 1], allocatedDuring);
            Assert.Equal(0, allocatedDuring);

            // Live-play fast path timing and allocation check.
            foreach (FixtureDecision d in fixture.Decisions.Take(30))
            {
                inference.DecideForPlay(d.Features, d.TokenMask, d.ActionMask);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();

            var playTimes = new List<double>(fixture.Decisions.Count);
            foreach (FixtureDecision d in fixture.Decisions)
            {
                watch.Restart();
                inference.DecideForPlay(d.Features, d.TokenMask, d.ActionMask);
                watch.Stop();
                playTimes.Add(watch.Elapsed.TotalMilliseconds);
            }

            long playAllocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < fixture.Decisions.Count; i++)
            {
                FixtureDecision d = fixture.Decisions[i];
                inference.DecideForPlay(d.Features, d.TokenMask, d.ActionMask);
            }

            long playAllocatedDuring = GC.GetAllocatedBytesForCurrentThread() - playAllocatedBefore;
            playTimes.Sort();
            log.WriteLine("{0} (DecideForPlay): {1} passes on {2}: mean {3:F3} ms, median {4:F3} ms, 95th percentile {5:F3} ms, worst {6:F3} ms; "
                + "allocated {7} bytes", name, playTimes.Count, RuntimeInformation.FrameworkDescription, playTimes.Average(),
                playTimes[playTimes.Count / 2], playTimes[(int)(playTimes.Count * 0.95)], playTimes[playTimes.Count - 1], playAllocatedDuring);
            Assert.Equal(0, playAllocatedDuring);
        }
    }
}
