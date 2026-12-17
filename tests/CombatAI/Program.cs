using System.IO.Compression;
using Sts2Solver;
using Sts2Solver.Ai.Combat;
using Sts2Solver.Ai.Combat.Policy;
using Sts2Solver.Simulation.Combat;

static void Check(bool success, string message)
{
    if (!success) throw new InvalidDataException(message);
}

// Pinned rank-Yu/sts2-solver MIT regression input. Only the test executable embeds it.
// The snapshot contains an Ironclad with two enemies and fire, block and strength potions.
static SearchCase Fixture()
{
    using var stream = typeof(Program).Assembly.GetManifestResourceStream("potions.br")
        ?? throw new InvalidDataException("Missing offline battle fixture.");
    using var uncompressed = new BrotliStream(stream, CompressionMode.Decompress);
    using var bytes = new MemoryStream();
    uncompressed.CopyTo(bytes);
    var request = SearchCodec.DecodeRequest(bytes.ToArray());
    var root = request.Battles.Single();
    var scorer = request.Options.Scorer!.RulesForCodec;
    Array.Clear(scorer.PotionStrategicCost);
    return request with
    {
        Options = request.Options with
        {
            Ordering = new RouteOrdering(root.Player.CurrentHp, scorer.BossHpRelief, scorer.PostCombatRelicHeal),
            Potions = new PotionPolicy(new PotionStrategySnapshot(PotionUseMode.Smart, []), false),
            InitialPlayerTurn = root.PlayerTurn,
        },
    };
}

static async Task<CombatPlanResult> Win(SearchCase request, int milliseconds = 2000)
{
    byte[] frozen = SearchCodec.EncodeRequest(request);
    var result = await CombatPlanner.SearchAsync(request, milliseconds, CancellationToken.None);
    Check(SearchCodec.EncodeRequest(request).AsSpan().SequenceEqual(frozen), "Search mutated the source.");
    var replay = result.Route ?? throw new InvalidDataException(result.Error);
    Check(replay.Count > 0 && replay.Victory && replay.Actions[^1].After.Outcome == Outcome.Victory,
        "An incomplete result escaped the planner.");
    Check(result.ExpandedNodes > 0 && result.PeakBytes is > 0 and <= CombatPlanner.MemoryBytes,
        "Invalid node or memory accounting.");
    Check(result.PotionUses == replay.Actions.Count(a => a.Action.Kind == PlayerActionKind.UsePotion),
        "Potion count does not match the route.");
    Check(result.HpLost == replay.Actions[^1].After.Counter(Counter.CumulativeHpLost)
        - replay.Root.Counter(Counter.CumulativeHpLost), "Damage includes an earlier turn.");
    Console.WriteLine($"CombatAI win: actions={replay.Count} hpLost={result.HpLost} potions={result.PotionUses} "
        + $"ms={result.ElapsedMs} expanded={result.ExpandedNodes} peakBytes={result.PeakBytes}");
    return result;
}

static async Task MustCancel(Task<CombatPlanResult> job)
{
    try
    {
        await job;
        throw new InvalidDataException("A cancelled search published a result.");
    }
    catch (OperationCanceledException)
    {
        Check(job.IsCanceled, "Cancellation was reported as a fault.");
    }
}

var fixture = Fixture();
var full = await Win(fixture);
Check(full.Route!.Actions.Any(a => a.Action.Kind == PlayerActionKind.EndTurn), "Expected a multi-turn fight.");

Battle turn = fixture.Battles[0];
turn.Enemies[0].Creature.CurrentHp = 5;
turn.Enemies[1].Creature.CurrentHp = 5;
turn.SetCounter(Counter.CumulativeHpLost, 2);
var easy = fixture with { Battles = [turn] };
var free = await Win(easy, 1000);
Check(free is { HpLost: 0, PotionUses: 0 }, "A potion was wasted on a lossless two-strike win.");

turn.Energy = 1;
turn.Enemies[1].Creature.CurrentHp = 20;
var pressured = fixture with { Battles = [turn] };
var smart = await Win(pressured);
Check(smart is { HpLost: 0, PotionUses: 1 }
    && smart.Route!.Actions.Any(a => a.Action.Kind == PlayerActionKind.UsePotion
        && a.Action.PotionSlot == 0 && a.Action.Target == Limits.FirstEnemyOwner + 1),
    "Expected a targeted fire potion to prevent damage.");
var disabled = fixture.Options with { Potions = PotionPolicy.Disabled };
var costly = await Win(pressured with { Options = disabled });
Check(costly.HpLost > smart.HpLost && costly.PotionUses == 0, "Potion policy or damage priority failed.");

turn.Player.CurrentHp = 1;
var lost = await CombatPlanner.SearchAsync(fixture with { Battles = [turn], Options = disabled },
    1000, CancellationToken.None);
Check(lost.Route == null && lost.Error != null && lost.ExpandedNodes > 0, "A losing line was returned.");
turn.Phase = PlayerPhase.End;
var invalid = await CombatPlanner.SearchAsync(fixture with { Battles = [turn] }, 1000, CancellationToken.None);
Check(invalid.Route == null && invalid.ExpandedNodes == 0, "An unstable turn was searched.");

// Exercise cancellation at an actual retention checkpoint without timing-dependent sleeps.
using var cancelled = new CancellationTokenSource();
var cancellable = fixture with { Options = fixture.Options with { RetentionCheckpoint = cancelled.Cancel } };
await MustCancel(CombatPlanner.SearchAsync(cancellable, 2000, cancelled.Token));
await MustCancel(CombatPlanner.SearchAsync(easy, 1000, cancelled.Token));
await Win(easy, 6000);
Console.WriteLine("CombatAI regression checks passed.");
