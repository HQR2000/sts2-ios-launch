// Port of the live import/reconciliation flow in rank-Yu/sts2-solver, src/Mod/Combat/
// CombatSessionController.cs and CombatTurnDeployer.cs at 7311dc83 (MIT, © 2026 rank-Yu).
// The iOS host is opt-in. No game objects are passed to the search thread.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Port;
using Sts2Solver.Import;
using Sts2Solver.Simulation.Combat;
using Status = Godot.Collections.Dictionary;

namespace Sts2Solver;

internal static class ModLog
{
    internal static void Info(string text) => GD.Print($"[CombatAI] {text}");
    internal static void Error(string text) => GD.Print($"[CombatAI] ERROR {text}");
}

internal static class CombatAssistant
{
    private static Session? _active;
    private static Task<SearchPolicyConfiguration>? _policy;
    private static bool _installed;

    [ModuleInitializer]
    internal static void Register() => PortHooks.AfterEssentialInit += Install;

    private static void Install()
    {
        if (_installed) return;
        _installed = true;
        Engine.Singleton.SetMeta("port_combat_ai_status", Callable.From(GetStatus));
        Engine.Singleton.SetMeta("port_combat_ai_action", Callable.From<string, bool>(Command));
        var tree = (SceneTree)Engine.GetMainLoop();
        if (tree.Root.GetNodeOrNull("PortAppState") is { } relay)
        {
            relay.Connect("focus_lost", Callable.From(Interrupt));
            relay.Connect("entered_background", Callable.From(Interrupt));
        }
        CombatManager.Instance.CombatBegan += Begin;
        CombatManager.Instance.CombatEnded += _ => Close();
        tree.ProcessFrame += Tick;
        // Initialize the reflection-based content registry off the UI thread, once.
        _policy = Task.Run(() => new SearchPolicyConfiguration
        {
            IgnoreGrowthRewards = true,
            ActTransitionBossHpStrategy = SearchBossHpStrategy.MinimizeHpLoss,
            FinalBossHpStrategy = SearchBossHpStrategy.MinimizeHpLoss,
            PotionThresholdOverrides = Enumerable.Range(0, Registry.PotionCount)
                .ToDictionary(i => Registry.Potion((ushort)i).NativeId, _ => 0, StringComparer.Ordinal),
        });
        ModLog.Info("installed, v0.111.1 single-player standard");
    }

    private static void Begin(CombatState combat)
    {
        Close();
        if (combat.Players.Count != 1 || combat.RunState is not RunState { GameMode: GameMode.Standard } run
            || RunManager.Instance.NetService?.Type != NetGameType.Singleplayer) return;
        try
        {
            _active = new Session(combat, run, combat.Players[0]);
        }
        catch (Exception error)
        {
            ModLog.Error($"cannot initialize combat assistant: {error}");
        }
    }

    private static void Interrupt() => _active?.Pause("游戏已切到后台");
    private static void Close()
    {
        _active?.Dispose();
        _active = null;
    }

    private static Status GetStatus() => _active?.Status() ?? new Status { ["visible"] = false };
    private static bool Command(string command) => _active?.Command(command) == true;

    private static void Tick()
    {
        if (_active is not { } session) return;
        if (!ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), session.Combat)
            || CombatManager.Instance.IsOverOrEnding || RunManager.Instance.IsCleaningUp)
        {
            Close();
            return;
        }
        // Never let an unsupported model or a failed async action take down the game loop.
        try { session.Tick(); }
        catch (Exception error)
        {
            ModLog.Error(error.ToString());
            session.Pause(error is InvalidOperationException ? error.Message : "当前局面无法安全求解，请手动操作");
        }
    }

    private sealed class Session : IDisposable
    {
        private const int DefaultBudget = 2500;
        internal CombatState Combat { get; }
        private readonly Player _player;
        private readonly ActionQueueSet _queue;
        private readonly LiveCombatTracker _tracker;
        private readonly Rules? _rules;
        private CancellationTokenSource? _lifetime;
        private Task<CombatPlanResult>? _search;
        private Task? _action;
        private ReplayedRoute? _route;
        private int _index, _budget = DefaultBudget, _loss = -1, _turns = -1;
        private long _elapsed, _started;
        private string _mode = "idle", _detail = "仅限本场战斗 · 允许自动用药", _recommendation = "";
        private bool _submitting, _ready, _needsSearch;
        private int _deviations;

        internal Session(CombatState combat, RunState run, Player player)
        {
            Combat = combat;
            _player = player;
            // Freeze the rules and tracker together. Enemies killed before the player
            // opens the panel disappear from Combat.Enemies but keep their original IDs.
            long start = Stopwatch.GetTimestamp();
            try
            {
                _rules = RulesCompiler.Compile(combat, player, run);
                ModLog.Info($"rules ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1}");
            }
            catch (Exception error)
            {
                ModLog.Error($"unsupported combat: {error}");
                Pause("暂不支持本次战斗，请手动操作");
            }
            _tracker = new LiveCombatTracker(combat, static () => true); // Local selector preserves native choice pauses.
            _queue = RunManager.Instance.ActionQueueSet;
            _queue.ActionEnqueued += OnEnqueued;
        }

        internal Status Status() => new()
        {
            ["visible"] = true, ["mode"] = _mode, ["searching"] = _search != null,
            ["detail"] = _detail, ["recommendation"] = _recommendation,
            ["loss"] = _loss, ["turns"] = _turns,
            ["elapsed_ms"] = _search == null ? _elapsed : System.Environment.TickCount64 - _started,
        };

        // Dropping the task references is the generation barrier. A cancelled worker can
        // finish later but has no callbacks into the game or access to a newer session.
        private void Cancel()
        {
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            _action = null;
            _search = null;
            _route = null;
            _needsSearch = _ready = false;
            _recommendation = "";
            _turns = _loss = -1;
        }

        internal void Pause(string reason)
        {
            Cancel();
            _mode = "paused";
            _detail = reason;
            ModLog.Info($"paused {reason}");
        }

        public void Dispose()
        {
            _queue.ActionEnqueued -= OnEnqueued;
            _tracker.Detach(Combat);
            Cancel();
        }

        private void OnEnqueued(GameAction action)
        {
            if (_submitting || _lifetime == null || action.OwnerId != _player.NetId
                || action is not (PlayCardAction or EndPlayerTurnAction or UsePotionAction or DiscardPotionGameAction)) return;
            if (_mode == "auto") Pause("检测到手动操作");
            else Request(false, DefaultBudget);
        }

        internal bool Command(string command)
        {
            if (_rules == null) return false;
            if (command == "pause") { Pause("已交还操作"); return true; }
            if (_action != null) return false;
            switch (command)
            {
                case "auto":
                    if (_route != null && _mode == "advice")
                        _mode = "auto"; // Tick must still validate the complete live snapshot.
                    else Request(true, DefaultBudget);
                    break;
                case "advise": Request(false, DefaultBudget); break;
                case "replan": Request(_mode == "auto", DefaultBudget); break;
                case "extend": Request(_mode == "auto", checked(_budget + 5000)); break;
                default: return false;
            }
            return true;
        }

        private void Request(bool auto, int budget)
        {
            Cancel();
            _budget = budget;
            _mode = auto ? "auto" : "advice";
            _elapsed = 0;
            _deviations = 0;
            _detail = "等待进入可出牌阶段";
            _lifetime = new CancellationTokenSource();
            _needsSearch = true;
        }

        internal void Tick()
        {
            if (_lifetime == null) return;
            if (_action != null)
            {
                if (!_action.IsCompleted) return;
                _action.GetAwaiter().GetResult();
                _action = null;
                var step = _route![_index++];
                if (step.After.Outcome != Outcome.None)
                {
                    Cancel();
                    _mode = "idle";
                    _detail = "战斗结算中";
                    return;
                }
                if (!Matches(step.After)) { ReconcileFailure(); return; }
                _tracker.Observe(step.After);
                _deviations = 0;
                _ready = false;
                return;
            }

            if (!CombatExecutor.CanAct(Combat, _player))
            {
                if (_mode == "auto" && !CombatExecutor.HasControl(Combat))
                    Pause("已交还操作，请确认当前界面");
                return;
            }
            if (!_ready) { _ready = true; return; }
            if (_needsSearch)
            {
                if (_policy is not { IsCompleted: true }) return;
                StartSearch(_policy.GetAwaiter().GetResult());
                return;
            }
            if (_search != null)
            {
                if (!_search.IsCompleted) return;
                CombatPlanResult result = _search.GetAwaiter().GetResult();
                _search = null;
                _elapsed = result.ElapsedMs;
                ModLog.Info($"search ms={_elapsed} nodes={result.ExpandedNodes} peak={result.PeakBytes} " +
                    $"loss={result.HpLost} potions={result.PotionUses} error={result.Error}");
                if (result.Route is not { Victory: true, Count: > 0 } route)
                {
                    Pause("未找到获胜路线，可加时或手动操作");
                    return;
                }
                _route = route;
                _index = 0;
                _loss = result.HpLost;
                _turns = route[route.Count - 1].Before.PlayerTurn - route.Root.PlayerTurn + 1;
            }
            else if (_mode != "auto") return;

            if (_route == null || _index >= _route.Count) { Pause("请重新计算"); return; }
            var next = _route[_index];
            if (!Matches(next.Before)) { ReconcileFailure(); return; }
            _recommendation = Describe(next);
            _detail = _mode == "auto" ? "正在自动出牌 · 可随时暂停" : "仅显示建议 · 不会自动操作";
            if (_mode != "auto") return;
            _submitting = true;
            try
            {
                _action = CombatExecutor.ExecuteAsync(Combat, _player, next, _lifetime.Token);
            }
            finally { _submitting = false; }
        }

        private void StartSearch(SearchPolicyConfiguration policy)
        {
            long capture = Stopwatch.GetTimestamp();
            Battle root = _tracker.ImportRoot(Combat, _player, _rules!);
            var request = SearchRequestCompiler.CompileRequest(Combat, _player, _rules!, root,
                SearchPolicyCapture.Capture(Combat, _player, policy), EvaluationRootFacts.Default,
                SearchPerformanceProfile.For(SearchPerformanceTier.Low), false, CombatPlanner.MemoryBytes);
            _needsSearch = false;
            _started = System.Environment.TickCount64;
            _detail = $"正在推演 · 预算 {_budget / 1000.0:0.#} 秒";
            _search = CombatPlanner.SearchAsync(request, _budget, _lifetime!.Token);
            ModLog.Info($"capture ms={Stopwatch.GetElapsedTime(capture).TotalMilliseconds:F1} turn={root.PlayerTurn}");
        }

        private bool Matches(in Battle expected)
        {
            var live = _tracker.ImportForComparison(Combat, _player, _rules!, expected);
            if (BattleReconciler.Same(expected, live)) return true;
            ModLog.Info($"deviation index={_index} {BattleReconciler.Diff(expected, live).FirstOrDefault()}");
            return false;
        }

        private void ReconcileFailure()
        {
            if (++_deviations > 1) { Pause("连续两次状态不符，请手动操作"); return; }
            _route = null;
            _loss = _turns = -1;
            _recommendation = "";
            _detail = "局面已改变，正在重新计算";
            _needsSearch = true;
        }

        private string Describe(ReplayedAction next)
        {
            var lines = new List<string>();
            for (int i = _index; i < _route!.Count && lines.Count < 3; i++)
            {
                var step = _route[i];
                if (step.Before.PlayerTurn != next.Before.PlayerTurn) break;
                var move = step.Action;
                string name;
                if (move.Kind == PlayerActionKind.EndTurn) name = "结束回合";
                else if (move.Kind == PlayerActionKind.UsePotion)
                {
                    string id = Registry.Potion((ushort)(step.Before.Potions[move.PotionSlot] - 1)).NativeId;
                    name = "用 " + (RulesCompiler.CanonicalPotionModels.TryGetValue(id, out var potion)
                        ? potion.Title.GetFormattedText() : id);
                }
                else
                {
                    var card = step.Before.Cards[move.HandIndex];
                    string id = Registry.Card(card.Id).NativeId;
                    string title = RulesCompiler.CanonicalCardModels.TryGetValue(id, out var model)
                        ? model.Title : id;
                    name = $"手牌{move.HandIndex + 1} {title}" + (card.Upgrade > 0 ? "+" : "");
                }
                int enemy = move.Target - Limits.FirstEnemyOwner;
                if (enemy >= 0 && enemy < step.Before.EnemyCount
                    && Combat.GetCreature(step.Before.Enemies[enemy].CombatId) is { } target)
                {
                    int slot = 1;
                    foreach (var creature in Combat.Enemies)
                    {
                        if (ReferenceEquals(creature, target)) break;
                        slot++;
                    }
                    name += $" → {slot}.{target.Name}";
                }
                lines.Add(name);
            }
            return string.Join("\n", lines);
        }
    }
}
