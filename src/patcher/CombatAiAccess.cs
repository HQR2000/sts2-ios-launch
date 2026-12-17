using Mono.Cecil;

// Narrow v0.111.1 read surface for Sts2Solver.Import. Keep the desktop publicizer out of the
// runtime. Fail the build on a missing member instead of guessing at a changed combat model.
internal static class CombatAiAccess
{
    internal static void Apply(ModuleDefinition module)
    {
        TypeDefinition Model(string name) => module.GetType("MegaCrit.Sts2.Core." + name)
            ?? throw new InvalidOperationException($"Combat AI needs {name} in v0.111.1");
        void Expose(string name, params string[] members)
        {
            var model = Model(name);
            foreach (var member in members)
            {
                if (member.StartsWith("get_", StringComparison.Ordinal))
                    model.Methods.Single(m => m.Name == member).IsPublic = true;
                else
                    model.Fields.Single(f => f.Name == member).IsPublic = true;
            }
        }

        Expose("Combat.CombatState", "_nextCreatureId");
        Expose("Combat.History.CombatHistoryEntry", "_playerTurnNumbers");
        Expose("Entities.Cards.CardEnergyCost", "_base", "_localModifiers");
        Expose("Models.CardModel", "get_HasSingleTurnRetain", "get_HasSingleTurnSly", "_temporaryStarCosts");
        Expose("Models.Enchantments.Glam", "_usedThisCombat");
        Expose("Models.Enchantments.Momentum", "_extraDamage");
        Expose("Models.Powers.RitualPower", "_wasJustAppliedByEnemy");
        Expose("Models.Powers.SlothPower", "_cardsPlayedThisTurn");
        Expose("Models.Relics.ArtOfWar", "_anyAttacksPlayedLastTurn", "_anyAttacksPlayedThisTurn");
        Expose("Models.Relics.BeatingRemnant", "_damageReceivedThisTurn");
        Expose("Models.Relics.BeltBuckle", "_dexterityApplied");
        Expose("Models.Relics.BrilliantScarf", "_cardsPlayedThisTurn");
        Expose("Models.Relics.BurningSticks", "_wasUsedThisCombat");
        Expose("Models.Relics.DemonTongue", "_triggeredThisTurn");
        Expose("Models.Relics.JossPaper", "_etherealCount");
        Expose("Models.Relics.Kunai", "_attacksPlayedThisTurn");
        Expose("Models.Relics.Kusarigama", "_attacksPlayedThisTurn");
        Expose("Models.Relics.LetterOpener", "_skillsPlayedThisTurn");
        Expose("Models.Relics.Metronome", "_orbsChanneled");
        Expose("Models.Relics.MiniRegent", "_usedThisTurn");
        Expose("Models.Relics.MusicBox", "_wasUsedThisTurn");
        Expose("Models.Relics.OrnamentalFan", "_attacksPlayedThisTurn");
        Expose("Models.Relics.PaelsEye", "_usedThisCombat", "_wasOwnerPartOfLastPlayerTurn");
        Expose("Models.Relics.PaelsLegion", "_affectedCardPlay", "_cooldown", "_triggeredBlockLastTurn");
        Expose("Models.Relics.PaelsTears", "_hadLeftoverEnergy");
        Expose("Models.Relics.Permafrost", "_activatedThisCombat");
        Expose("Models.Relics.Pocketwatch", "_cardsPlayedLastTurn", "_cardsPlayedThisTurn");
        Expose("Models.Relics.RainbowRing", "_activationCountThisTurn", "_powersPlayedThisTurn");
        Expose("Models.Relics.RedSkull", "_strengthApplied");
        Expose("Models.Relics.Regalite", "_usedThisTurn");
        Expose("Models.Relics.Shuriken", "_attacksPlayedThisTurn");
        Expose("Models.Relics.ThrowingAxe", "_usedThisCombat");
        Expose("Models.Relics.Vambrace", "_blockGainedThisCombat");
        Expose("Models.Relics.VelvetChoker", "_cardsPlayedThisTurn");
        Expose("Unlocks.UnlockState", "_encountersSeen", "_unlockedEpochIds");

        foreach (var power in new[] {
            "ChainsOfBinding", "DarkEmbrace", "Feral", "HardenedShell",
            "Hellraiser", "Juggling", "Panache", "VoidForm"
        })
            Model($"Models.Powers.{power}Power/Data").IsNestedPublic = true;
        Console.WriteLine("Enabled v0.111.1 combat AI import access");
    }
}
