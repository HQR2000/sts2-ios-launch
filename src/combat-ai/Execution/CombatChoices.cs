// Adapted from rank-Yu/sts2-solver, src/Mod/Combat/{PlannedNativeSelector,NativeChoiceHandoff}.cs
// at 7311dc83f8a7eeceb0937659e91b5c4ef0dbdb39 (MIT, © 2026 rank-Yu). Based on
// CombatSolver's PlannedCardSelector at a62f1850 (MIT, © 2026 Torch1230 and contributors).
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.TestSupport;
using Sts2Solver.Simulation.Combat;
using ICardSelector = MegaCrit.Sts2.Core.TestSupport.ICardSelector;

namespace Sts2Solver;

/// <summary>Intercept only the explicit selections from this action, including its enemy turn.</summary>
internal sealed class CombatChoices : ICardSelector, IDisposable
{
    private readonly CombatState _combat;
    private readonly Player _player;
    private readonly CancellationToken _token;
    private readonly PlannedChoice[] _choices;
    private readonly int _turn;
    private readonly IDisposable? _scope;
    private readonly CancellationTokenRegistration _registration;
    private int _index;

    internal bool HandedOff { get; private set; }
    internal int PendingCount => _choices.Length - _index;

    internal CombatChoices(CombatState combat, Player player, int turn,
        PlannedChoice[] choices, CancellationToken token)
    {
        _combat = combat;
        _player = player;
        _token = token;
        _turn = turn;
        _choices = [.. choices.Where(static c => !c.Implicit)];
        if (_choices.Length == 0)
            return;

        // The local path preserves native choice IDs, pause/resume, and replay events.
        // The global selector would also intercept card rewards outside combat.
        _scope = CardSelectCmd.PushSelector(this, localOnly: true);
        _registration = token.Register(() =>
        {
            if (NGame.IsMainThread())
                _scope.Dispose();
        });
    }

    public void Dispose()
    {
        _registration.Dispose();
        _scope?.Dispose();
    }

    public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options,
        int minSelect, int maxSelect)
    {
        var live = options.ToList();
        try
        {
            if (!_token.IsCancellationRequested && !HandedOff && PendingCount > 0
                && NGame.IsMainThread() && CombatExecutor.HasControl(_combat)
                && Matches(_choices[_index], live, minSelect, maxSelect, out var selected))
            {
                if (++_index == _choices.Length)
                    _scope?.Dispose();
                return Task.FromResult<IEnumerable<CardModel>>(selected);
            }
        }
        catch (UnsupportedException error) { ModLog.Error(error.Message); }
        catch (InvalidDataException error) { ModLog.Error(error.Message); }

        HandedOff = true;
        _scope?.Dispose();
        return NativeChoiceHandoff.SelectAsync(_player, live, minSelect, maxSelect, $"turn={_turn}");
    }

    private bool Matches(PlannedChoice choice, List<CardModel> live, int min, int max,
        out CardModel[] selected)
    {
        selected = [];
        if (_player.PlayerCombatState is not { } state)
            return false;
        bool phaseMatches = choice.Request.Timing switch
        {
            ChoiceTiming.Action => state.TurnNumber == _turn && state.Phase == PlayerTurnPhase.Play,
            ChoiceTiming.PlayerTurnEnd => state.TurnNumber == _turn && _combat.CurrentSide == CombatSide.Player,
            ChoiceTiming.EnemyTurn => _combat.CurrentSide == CombatSide.Enemy,
            ChoiceTiming.PlayerTurnStart => state.TurnNumber == _turn + 1
                && state.Phase is PlayerTurnPhase.Start or PlayerTurnPhase.AutoPrePlay,
            _ => false,
        };
        if (!phaseMatches || Math.Min(min, live.Count) != choice.Request.MinCount
            || Math.Min(max, live.Count) != choice.Request.MaxCount
            || !PlannedNativeSelector.TryMapOptions(_player, choice, live, "iOS", out int[] map, out _))
            return false;

        // Upstream matches pile positions, references, IDs and upgrades. Also reject
        // ambiguous mappings and mismatched enchantments or afflictions.
        var expected = choice.OptionsAreGenerated ? choice.GeneratedOptions : choice.PileOptions;
        var seen = new bool[live.Count];
        for (int i = 0; i < map.Length; i++)
        {
            int index = map[i];
            if (seen[index] || NativeCardIdentity.From(expected[i]) != NativeCardIdentity.From(live[index]))
                return false;
            seen[index] = true;
        }
        selected = [.. choice.SelectedIndexes().Select(index => live[map[index]])];
        return selected.Length >= choice.Request.MinCount && selected.Length <= choice.Request.MaxCount;
    }

    // In v0.111.1 only the global selector can be called for a card reward.
    public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options,
        IReadOnlyList<CardRewardAlternative> alternatives)
        => throw new NativeChoicePlanMismatchException("战斗助手不处理卡牌奖励。");
}

internal sealed class NativeChoicePlanMismatchException(string message) : InvalidOperationException(message);

/// <summary>The game owns this task after handoff. Pausing the AI must leave the choice playable.</summary>
internal static class NativeChoiceHandoff
{
    internal static Task<IEnumerable<CardModel>> SelectAsync(Player player, IReadOnlyList<CardModel> options,
        int minSelect, int maxSelect, string owner)
    {
        if (!NGame.IsMainThread() || NCombatRoom.Instance is not { } room || !room.IsInsideTree())
            return Task.FromCanceled<IEnumerable<CardModel>>(new CancellationToken(true));
        if (options.Count == 0)
            return Task.FromResult(Enumerable.Empty<CardModel>());

        ModLog.Info($"Manual choice {owner}, {options.Count} options, {minSelect}..{maxSelect}");
        // ICardSelector doesn't receive the original prompt. Use the localized “Select”
        // label without guessing whether these cards will be exhausted, discarded, etc.
        CardSelectorPrefs prefs = new(new("settings_ui", "INPUT_SETTINGS.INPUT_TITLE.select"),
            Math.Min(minSelect, options.Count), Math.Min(maxSelect, options.Count));
        if (player.PlayerCombatState is { } state
            && options.All(card => state.Hand.Cards.Any(inHand => ReferenceEquals(inHand, card))))
            return room.Ui.Hand.SelectCards(prefs, card => options.Any(c => ReferenceEquals(c, card)), null);

        if (NOverlayStack.Instance is not { } overlays)
            return Task.FromCanceled<IEnumerable<CardModel>>(new CancellationToken(true));
        room.Ui.Hand.CancelAllCardPlay();
        NSimpleCardSelectScreen screen = NSimpleCardSelectScreen.Create(options, prefs);
        overlays.Push(screen);
        return screen.CardsSelected();
    }
}
