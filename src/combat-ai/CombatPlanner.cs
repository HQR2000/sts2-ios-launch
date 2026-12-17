// Scheduling and replay use rank-Yu/sts2-solver, src/Mod/Combat/CombatSearchRunner.cs
// at 7311dc83f8a7eeceb0937659e91b5c4ef0dbdb39 (MIT), based on CombatSolver
// src/Runtime/SolverController.cs at 5c773caa (MIT, Copyright 2026 Torch1230 and contributors).
using System.Diagnostics;
using Sts2Solver.Ai.Combat;
using Sts2Solver.Ai.Combat.Policy;
using Sts2Solver.Simulation.Combat;

namespace Sts2Solver;

internal sealed record CombatPlanResult(ReplayedRoute? Route, int HpLost, int PotionUses,
    long ElapsedMs, long ExpandedNodes, long PeakBytes, string? Error);

/// <summary>Works exclusively on a frozen, single-root player turn. No Godot or game calls.</summary>
internal static class CombatPlanner
{
    internal const long MemoryBytes = 128L << 20;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly WorkerScheduler Scheduler = new();

    // A restart may race the previous request's cancellation. Wait off the game thread until
    // the previous search has exited before creating another stack or acquiring storage.
    internal static async Task<CombatPlanResult> SearchAsync(SearchCase searchCase, int milliseconds,
        CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(milliseconds);
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Factory.StartNew(() => Search(searchCase, milliseconds, token),
                token, TaskCreationOptions.RunContinuationsAsynchronously, Scheduler).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private sealed class WorkerScheduler : TaskScheduler
    {
        protected override void QueueTask(Task task)
            => new Thread(() => TryExecuteTask(task), SearchMemoryBudget.ThreadStackReserveBytes)
            {
                IsBackground = true, Name = "STS2 Combat AI",
            }.Start();

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task>? GetScheduledTasks() => null;
    }

    private static CombatPlanResult Search(SearchCase source, int milliseconds, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var storage = new SearchStorage();
        long expanded = 0, peak = 0;
        CombatPlanResult Failed(string reason)
            => new(null, 0, 0, clock.ElapsedMilliseconds, expanded, peak, reason);

        if (source.Battles.Length != 1 || source.TurnSetupPlans != null
            || source.Battles[0] is not { Side: Side.Player, Phase: PlayerPhase.Play, Outcome: Outcome.None })
            return Failed("当前不是可出牌的玩家回合。");

        // A small first pass finds an inexpensive line quickly. Wider passes can improve it
        // or use potions. The upstream plan assigns each pass a fresh time limit, so its
        // deadline must also be bounded by a single wall clock for the whole request.
        int width = Math.Clamp(milliseconds / 160, 8, 48);
        var plan = new SearchPlan(width, width / 2, width * 3 / 2, width, MemoryBytes)
        {
            MillisecondsPerWidth = (milliseconds / 4 + 100) / width,
            NodesPerWidth = SearchPresets.NodesPerWidth,
        };
        // Rank predicted combat damage before any room-clear or relic healing.
        var options = source.Options with
        {
            SearchThreads = 1,
            SearchMemoryBudgetBytes = MemoryBytes,
            Ordering = new RouteOrdering(source.Battles[0].Player.CurrentHp, BossHpRelief.None,
                PostCombatRelicHealProfile.None),
        };
        // Apply the same zero HP price to newly generated potions as the captured belt.
        int[] price = new int[Registry.PotionCount];
        var request = source with { Options = options, Rules = source.Rules.WithPotionStrategicCosts(price, price) };
        var routes = new Queue<PlayerAction[]?>();
        try
        {
            token.ThrowIfCancellationRequested();
            CombatSearchResult outcome = CombatSearchCoordinator.RunAsync(
                new CombatSearchRequest(request, plan), storage, RunMember, token).GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            expanded = outcome.ExpandedNodes;
            peak = outcome.SearchMemoryPeakBytes;
            if (outcome.Status != CombatSearchStatus.Victory || outcome.Beam is not { BestIsVictory: true })
                return Failed(outcome.Error ?? (outcome.MemoryBudgetExceeded
                    ? "搜索内存已达上限。" : "暂未找到获胜路线。"));

            // Only use passes whose route the coordinator successfully replayed and audited.
            // Keep a potion on equal HP even when spending it would finish a turn earlier.
            PlayerAction[]? best = null;
            int loss = int.MaxValue, uses = int.MaxValue;
            foreach (var member in outcome.Members)
            {
                if (!member.Ran) continue;
                var route = routes.Dequeue();
                if (route is not { Length: > 0 } || !member.Victory
                    || member.HpLost is not int hp || member.PotionUses is not int potions)
                    continue;
                if ((hp, potions).CompareTo((loss, uses)) < 0)
                    (loss, uses, best) = (hp, potions, route);
            }
            if (best == null)
                return Failed("没有可复核的获胜路线。");

            ref readonly Battle root = ref request.Battles[0];
            var replay = ReplayedRoute.Build(in root, request.Rules, best, expectedVictory: true);
            token.ThrowIfCancellationRequested();
            return new(replay, loss - root.Counter(Counter.CumulativeHpLost),
                best.Count(move => move.Kind == PlayerActionKind.UsePotion),
                clock.ElapsedMilliseconds, expanded, peak, null);
        }
        catch (UnsupportedException error) { return Failed(error.Message); }
        catch (CapacityException error) { return Failed(error.Message); }
        catch (InvalidDataException error) { return Failed(error.Message); }
        catch (InvalidOperationException error) { return Failed(error.Message); }

        ValueTask<SearchMemberMeasurement> RunMember(SearchCase member, SearchStorage shared,
            CancellationToken memberToken)
        {
            memberToken.ThrowIfCancellationRequested();
            long start = clock.ElapsedMilliseconds;
            BeamResult? result = null;
            try
            {
                if (start >= milliseconds)
                    return new(new SearchMemberMeasurement(null, "none", null, 0));
                var options = member.Options with
                {
                    DeadlineExpired = () => clock.ElapsedMilliseconds >= milliseconds
                        || member.Options.DeadlineExpired!(),
                };
                result = new BeamSolver(member.Rules, options).Solve(member.Battles, shared, memberToken);
                return new(new SearchMemberMeasurement(result, "ok", null, clock.ElapsedMilliseconds - start));
            }
            finally
            {
                routes.Enqueue(result is { BestIsVictory: true, PotionPolicySatisfied: true, BestRootIndex: 0 }
                    ? result.BestRoute : null);
            }
        }
    }
}
