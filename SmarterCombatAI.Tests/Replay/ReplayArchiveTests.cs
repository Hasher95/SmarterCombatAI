using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SmarterCombatAI.Brain.Control;
using SmarterCombatAI.Brain.Replay;
using Xunit;

namespace SmarterCombatAI.Tests.Replay
{
    public sealed class ReplayArchiveTests : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "sca-replay-" + Guid.NewGuid());

        [Fact]
        public async Task WritesTheHeaderBeforeCaptureAndPublishesOnlyTheCompleteFight()
        {
            using var archive = new ReplayArchive(directory, "test", new { Case = "test", Ruleset = "vanilla" });
            Assert.Empty(Directory.GetFiles(directory, "*.json"));
            string partial = Assert.Single(Directory.GetFiles(directory, "*.partial"));
            using (var reader = new StreamReader(new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            {
                Assert.StartsWith("{\"header\":{\"case\":\"test\",\"ruleset\":\"vanilla\"}", reader.ReadToEnd());
            }

            archive.Begin(new { Tick = 600 });
            await archive.AppendAsync(new object[] { new { Tick = 601, PawnId = 12, Kind = "Move" } }, Array.Empty<object>());
            await archive.AppendAsync(new object[] { new { Tick = 604, PawnId = 12, Kind = "Attack" } },
                new object[] { new { Tick = 630, Pawns = new[] { new { Id = 12, X = 6, Z = 3 } } } });
            Assert.Empty(Directory.GetFiles(directory, "*.json"));
            string path = archive.Complete(new { Tick = 630, Reason = "combat_ended", WinnerSide = (int?)0 });

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement fight = document.RootElement;
            Assert.Equal(600, fight.GetProperty("initial").GetProperty("tick").GetInt32());
            Assert.Equal(601, fight.GetProperty("commands")[0].GetProperty("tick").GetInt32());
            Assert.Equal(604, fight.GetProperty("commands")[1].GetProperty("tick").GetInt32());
            Assert.Equal(12, fight.GetProperty("observations")[0].GetProperty("pawns")[0].GetProperty("id").GetInt32());
            Assert.Equal(0, fight.GetProperty("outcome").GetProperty("winnerSide").GetInt32());
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory)));
        }

        [Fact]
        public async Task LaterDecisionsCannotOvertakeAnUnfinishedObservation()
        {
            using var archive = new ReplayArchive(directory, "worker", new { Case = "worker" });
            archive.Begin(new { Tick = 600 });
            var first = new ReplayObservation { Tick = 601, Sequence = 0, PawnId = 12 };
            var second = new ReplayObservation { Tick = 602, Sequence = 1, PawnId = 13 };
            second.Complete(new PolicyAction(ActionKind.Move, argument: 7));
            var batch = archive.AppendAsync(new object[] { first, second }, Array.Empty<object>());

            Assert.False(batch.IsCompleted);
            first.Complete(new PolicyAction(ActionKind.Idle));
            await batch.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            string path = archive.Complete(new { Tick = 604 });
            using var file = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement commands = file.RootElement.GetProperty("commands");
            Assert.Equal(601, commands[0].GetProperty("tick").GetInt32());
            Assert.Equal("idle", commands[0].GetProperty("action").GetProperty("kind").GetString());
            Assert.Equal(13, commands[1].GetProperty("pawnId").GetInt32());
            Assert.Equal(7, commands[1].GetProperty("action").GetProperty("argument").GetInt32());
        }

        [Fact]
        public async Task CancelledInferenceLeavesTheObservationWithoutAnAction()
        {
            using var archive = new ReplayArchive(directory, "cancelled", new { Case = "cancelled" });
            archive.Begin(new { Tick = 600 });
            var pending = new ReplayObservation { Tick = 601, PawnId = 12 };
            var batch = archive.AppendAsync(new object[] { pending }, Array.Empty<object>());

            pending.Cancel();
            await batch.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            string path = archive.Complete(new { Tick = 602 });
            using var file = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement observation = file.RootElement.GetProperty("commands")[0];
            Assert.Equal("observation", observation.GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, observation.GetProperty("action").ValueKind);
        }

        [Fact]
        public void DiscardingAFailedCaptureLeavesNoReadableArchive()
        {
            using (new ReplayArchive(directory, "test", new { Case = "test" }))
            {
            }

            Assert.Empty(Directory.GetFiles(directory));
        }

        public void Dispose() => Directory.Delete(directory, true);
    }
}
