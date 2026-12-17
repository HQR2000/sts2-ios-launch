// Adapted for single-action iOS execution from rank-Yu/sts2-solver, src/Mod/Combat/
// ActionDeployer.cs at 7311dc83f8a7eeceb0937659e91b5c4ef0dbdb39 (MIT, © 2026 rank-Yu).
// Original deployment pattern from CombatSolver src/Runtime/SolverController.cs
// at a62f1850 (MIT, © 2026 Torch1230 and contributors).
using System.Diagnostics;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Sts2Solver.Simulation.Combat;
using NativeCreature = MegaCrit.Sts2.Core.Entities.Creatures.Creature;

namespace Sts2Solver;

/// <summary>One native action per live snapshot. All game access stays on the Godot thread.</summary>
internal static class CombatExecutor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);
    private static bool _executing;

    internal static bool CanAct(CombatState combat, Player player)
        => NGame.IsMainThread() && !_executing && IsReady(combat, player);

    internal static bool HasControl(CombatState combat)
        => RunManager.Instance is { IsInProgress: true, IsPaused: false, IsCleaningUp: false,
                NetService.Type: NetGameType.Singleplayer }
            && CombatManager.Instance is { IsPaused: false, IsOverOrEnding: false } manager
            && ReferenceEquals(manager.DebugOnlyGetState(), combat)
            && NGame.IsGameFocusedWindow()
            && NCombatRoom.Instance is { Mode: CombatRoomMode.ActiveCombat } room && room.IsInsideTree()
            && ActiveScreenContext.Instance.IsCurrent(room)
            && NModalContainer.Instance?.OpenModal == null
            && NOverlayStack.Instance is { ScreenCount: 0 }
            && NTargetManager.Instance?.IsInSelection != true
            && room.Ui?.Hand is { InCardPlay: false, IsInCardSelection: false };

    private static bool IsReady(CombatState combat, Player player, CombatChoices? active = null)
        => HasControl(combat)
            && ReferenceEquals(LocalContext.GetMe(combat), player)
            && player.Creature.IsAlive && player.PlayerCombatState?.Phase == PlayerTurnPhase.Play
            && combat.CurrentSide == CombatSide.Player
            && !CombatManager.Instance.PlayerActionsDisabled
            && CombatManager.Instance.IsPartOfPlayerTurn(player)
            && !CombatManager.Instance.IsPlayerReadyToEndTurn(player)
            && RunManager.Instance.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase
            && RunManager.Instance.ActionExecutor is { IsRunning: false, IsPaused: false }
            && RunManager.Instance.ActionQueueSet.IsEmpty
            && NCombatRoom.Instance!.Ui.Hand.CurrentMode == NPlayerHand.Mode.Play
            && CardSelectCmd.Selector == null
            && (CardSelectCmd.LocalSelector == null || ReferenceEquals(CardSelectCmd.LocalSelector, active));

    internal static async Task ExecuteAsync(CombatState combat, Player player, ReplayedAction planned,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanAct(combat, player))
            throw new InvalidOperationException("当前无法自动出牌。");
        Battle before = planned.Before;
        Validate(combat, player, before);
        _executing = true;
        try
        {
            using var choices = new CombatChoices(combat, player, before.PlayerTurn, planned.Choices, token);
            GameAction action = Submit(combat, player, before, planned.Action, token);
            await WaitForResolution(combat, player, action, before.PlayerTurn, planned.After.IsOver, choices, token);
        }
        finally
        {
            _executing = false;
        }
    }

    private static void Validate(CombatState combat, Player player, in Battle expected)
    {
        PlayerCombatState live = player.PlayerCombatState!;
        if (live.TurnNumber != expected.PlayerTurn || combat.RoundNumber != expected.Round
            || live.Energy != expected.Energy || live.Stars != expected.Stars
            || player.Creature.CurrentHp != expected.Player.CurrentHp
            || player.Creature.Block != expected.Player.Block
            || live.Hand.Cards.Count != expected.HandCount || player.PotionSlots.Count != expected.PotionSlotCount)
            throw new InvalidOperationException("战斗状态已改变。");
        for (int i = 0; i < expected.HandCount; i++)
        {
            if (NativeCardIdentity.From(live.Hand.Cards[i]) != NativeCardIdentity.From(expected.Cards[i]))
                throw new InvalidOperationException("手牌已改变。");
        }
    }

    private static GameAction Submit(CombatState combat, Player player, in Battle before,
        PlayerAction step, CancellationToken token)
    {
        // 0.111.1 singleplayer raises ActionEnqueued synchronously, before execution or
        // cancellation. Scope the listener to this call so a later manual play cannot match.
        var queue = RunManager.Instance.ActionQueueSet;
        GameAction? captured = null;
        CardModel? card = null;
        void Capture(GameAction submitted)
        {
            if (submitted.OwnerId == player.NetId && (submitted switch
                {
                    PlayCardAction play => step.Kind == PlayerActionKind.PlayCard
                        && ReferenceEquals(play.NetCombatCard.ToCardModelOrNull(), card),
                    UsePotionAction use => step.Kind == PlayerActionKind.UsePotion
                        && use.PotionIndex == step.PotionSlot,
                    EndPlayerTurnAction => step.Kind == PlayerActionKind.EndTurn,
                    _ => false
                }))
                captured ??= submitted;
        }

        queue.ActionEnqueued += Capture;
        try
        {
            token.ThrowIfCancellationRequested();
            switch (step.Kind)
            {
                case PlayerActionKind.PlayCard:
                    if (step.HandIndex >= before.HandCount)
                        throw new InvalidOperationException("找不到计划中的手牌。");
                    card = player.PlayerCombatState!.Hand.Cards[step.HandIndex];
                    NativeCreature? target = ResolveTarget(combat, player, before, step.Target);
                    if (!card.CanPlayTargeting(target) || !card.TryManualPlay(target))
                        throw new InvalidOperationException("这张牌当前无法打出。");
                    break;
                case PlayerActionKind.UsePotion:
                    int slot = step.PotionSlot;
                    if (slot >= before.PotionSlotCount || before.Potions[slot] == 0
                        || !player.CanUseOrRemovePotions
                        || player.GetPotionAtSlotIndex(slot) is not { IsQueued: false } potion
                        || potion.Usage is not (PotionUsage.CombatOnly or PotionUsage.AnyTime)
                        || Registry.Potion((ushort)(before.Potions[slot] - 1)).NativeId != potion.Id.Entry)
                        throw new InvalidOperationException("计划中的药水已改变或无法使用。");
                    NativeCreature? recipient = ResolveTarget(combat, player, before, step.Target);
                    if (recipient == null && potion.IsValidTarget(player.Creature))
                        recipient = player.Creature;
                    if (!potion.IsValidTarget(recipient))
                        throw new InvalidOperationException("药水目标无效。");
                    potion.EnqueueManualUse(recipient);
                    break;
                case PlayerActionKind.EndTurn:
                    if (NCombatRoom.Instance!.Ui.EndTurnButton is not { IsEnabled: true } button
                        || CombatManager.Instance.IsPlayerReadyToEndTurn(player))
                        throw new InvalidOperationException("当前无法结束回合。");
                    button.CallReleaseLogic();
                    break;
                default:
                    throw new InvalidOperationException("无法识别的战斗操作。");
            }
            return captured ?? throw new InvalidOperationException("未确认操作入队，已停止自动出牌。");
        }
        finally
        {
            queue.ActionEnqueued -= Capture;
        }
    }

    private static NativeCreature? ResolveTarget(CombatState combat, Player player, in Battle before, byte owner)
    {
        if (owner == Limits.NoOwner)
            return null;
        if (owner == Limits.PlayerOwner)
            return player.Creature;
        if (owner == Limits.OstyOwner && player.Osty is { IsAlive: true } osty)
            return osty;
        int i = owner - Limits.FirstEnemyOwner;
        if ((uint)i >= before.EnemyCount)
            throw new InvalidOperationException("找不到战斗目标。");
        ref readonly Enemy predicted = ref before.Enemies[i];
        if (combat.GetCreature(predicted.CombatId) is not { IsAlive: true, IsHittable: true } enemy
            || enemy.CurrentHp != predicted.Creature.CurrentHp || enemy.Block != predicted.Creature.Block)
            throw new InvalidOperationException("战斗目标已改变。");
        return enemy;
    }

    private static async Task WaitForResolution(CombatState combat, Player player, GameAction action,
        int turn, bool terminal, CombatChoices choices, CancellationToken token)
    {
        NGame host = NGame.Instance!;
        long start = Stopwatch.GetTimestamp();
        long? settled = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (action.Exception != null || action.State == GameActionState.Canceled
                || action.CompletionTask is { IsCompleted: true, IsCompletedSuccessfully: false })
                throw new InvalidOperationException("游戏未完成这次操作。", action.Exception ?? action.CompletionTask.Exception);
            if (CombatManager.Instance.IsOverOrEnding)
                return;
            if (choices.HandedOff || !HasControl(combat))
                throw new InvalidOperationException("已交还操作，请手动完成当前选择。");
            if (Stopwatch.GetElapsedTime(start) > Timeout)
                throw new InvalidOperationException("等待战斗操作完成超时。");

            // EndPlayerTurnAction finishes before enemy effects and next-turn choices.
            // Recheck the native queue after another frame before accepting a new snapshot.
            bool ready = action.CompletionTask.IsCompletedSuccessfully
                && (action is not EndPlayerTurnAction || player.PlayerCombatState?.TurnNumber > turn)
                && IsReady(combat, player, choices);
            if (!ready)
                settled = null;
            else if (!settled.HasValue)
                settled = Stopwatch.GetTimestamp();
            else if (!terminal)
            {
                if (choices.PendingCount != 0)
                    throw new InvalidOperationException("实际选牌次数与计划不符。");
                return;
            }
            else if (Stopwatch.GetElapsedTime(settled.Value) >= TimeSpan.FromMilliseconds(500))
                throw new InvalidOperationException("战斗仍在继续，请重新计算。");
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }
}
