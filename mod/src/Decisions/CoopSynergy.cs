using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;

namespace SpireAdvisor.Decisions;

public readonly struct CoopWaitInfo
{
    public readonly string AllyName;
    public readonly string CardName;
    public readonly string AllCardsSummary;
    public readonly int ExtraCardCount;
    public readonly string CardId;
    public readonly string ReasonKind;
    public readonly ulong AllyStateFingerprint;

    public CoopWaitInfo(string allyName, string cardName, string cardId, string reasonKind, ulong allyStateFingerprint, string? allCardsSummary = null, int extraCardCount = 0)
    {
        AllyName = allyName;
        CardName = cardName;
        AllCardsSummary = string.IsNullOrEmpty(allCardsSummary) ? cardName : allCardsSummary;
        ExtraCardCount = extraCardCount;
        CardId = cardId;
        ReasonKind = reasonKind;
        AllyStateFingerprint = allyStateFingerprint;
    }
}

/// <summary>
/// Multiplayer combat: hold an attack (or the end of the turn) while a living ally still has a setup card they can pay for.
/// Already-vulnerable enemies do not keep a vulnerable setup on hold.
/// </summary>
public static class CoopSynergy
{
    private static readonly HashSet<string> AttackDebuffTier0 = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "FLANKING", "UNDERWORLD" };
    private static readonly HashSet<string> AttackDebuffTier1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "KNOCKDOWN", "TAG_TEAM" };
    private static readonly HashSet<string> AllyAttackBuffTier0 = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BLAZE", "COORDINATE", "ENRAPTURE", "CONCOCT", "SNEAKY" };
    private static readonly HashSet<string> VulnSkillTier0 = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DOMINATE", "EXPOSE", "KNOW_THY_PLACE", "PUTREFY", "SHOCKWAVE", "TAUNT", "THE_EMPRESS", "TREMBLE" };
    private static readonly HashSet<string> VulnAttackTier1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ASSASSINATE", "BASH", "BEAM_CELL", "BREAK", "COMET", "FALLING_STAR", "FEAR", "GAMMA_BLAST", "HIGH_FIVE", "HOBBLING_SHOT",
        "METEOR_SHOWER", "NAIL", "SQUASH", "THUNDERCLAP", "UPPERCUT", "UPROOT", "WAH_TOUCH",
    };
    private static readonly HashSet<string> AllyBlockBuffTier0 = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "YOGA", "ENRAPTURE", "FADE", "LIFT", "RALLY", "DEMONIC_SHIELD", "BEACON_OF_HOPE", "HIBERNATE", "COVERING_FIRE", "INTERCEPT",
        "TANK", "CONSTELLATION",
    };
    private static readonly HashSet<string> FreeCostBuffTier0 = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ENSEMBLE" };
    private static readonly HashSet<string> ResourceBuffTier0 = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ENSEMBLE", "ENERGY_SURGE", "BELIEVE_IN_YOU", "CONSTELLATION", "HUDDLE_UP", "TUTOR", "BLADE_SYMPHONY", "LARGESSE", "SELF_DEPRECATE", "IGNITION",
        "LEGION_OF_BONE",
    };
    private static readonly HashSet<string> PowerCopyTier0 = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "IMITATION_LEARNING" };

    public static CoopWaitInfo? CheckWait(RunState? run, Player? me, Decision? d, LegalAction planned)
    {
        if (run == null || me == null || d == null || run.Players.Count <= 1 || d.Kind != DecisionKind.Combat)
        {
            return null;
        }
        CombatManager cm = CombatManager.Instance;
        if (!cm.IsInProgress || d.Context is not CombatContext combat || combat.State == null)
        {
            return null;
        }
        bool playing = planned.Verb == Verb.PlayCard && planned.Source.Kind == RefKind.Card;
        bool ending = planned.Verb == Verb.EndTurn;
        if (!playing && !ending)
        {
            return null;
        }
        CardModel? card = playing ? planned.Source.Card : null;
        string id = card != null ? CardIdOf(card) : "";
        bool mineIsTier0Setup = card != null && IsTier0Setup(id);
        bool mineIsTier1Attack = card != null && IsTier1SetupAttack(id);
        int cost = card != null ? EffectiveEnergyCost(card) : 0;
        bool mineIsAttack = card != null && card.Type == CardType.Attack;
        bool mineGainsBlock = card != null && card.GainsBlock;
        bool mineIsPower = card != null && card.Type == CardType.Power;
        bool mineIsBully = string.Equals(id, "BULLY", StringComparison.OrdinalIgnoreCase);

        bool anyNotVulnerable = false;
        bool anyBlocked = false;
        bool anyDebilitateTarget = false;
        bool anyImpaled = false;
        if (mineIsAttack || ending)
        {
            if (mineIsAttack && planned.Target.Kind == RefKind.Creature && planned.Target.Creature is Creature one)
            {
                NoteEnemy(one);
            }
            else
            {
                List<Creature> enemies = combat.State._enemies;
                for (int i = 0; i < enemies.Count; i++)
                {
                    if (IsEnemyHittable(combat, i, enemies[i]))
                    {
                        NoteEnemy(enemies[i]);
                    }
                }
            }
        }

        bool handHasAttack = false;
        bool handHasBlock = false;
        if (ending && me.PlayerCombatState != null)
        {
            IReadOnlyList<CardModel> mine = me.PlayerCombatState.Hand.Cards;
            for (int i = 0; i < mine.Count; i++)
            {
                if (!IsCardPlayableSafe(mine[i]))
                {
                    continue;
                }
                if (mine[i].Type == CardType.Attack)
                {
                    handHasAttack = true;
                }
                if (mine[i].GainsBlock)
                {
                    handHasBlock = true;
                }
            }
        }

        List<Player>? extra = cm._turnState?.PlayersTakingExtraTurn;
        ulong fingerprint = ComputeAlliesFingerprint(run, cm, me);
        string? firstAlly = null;
        string? firstCard = null;
        string? firstCardId = null;
        string? firstReason = null;
        List<string>? matched = null;

        IReadOnlyList<Player> players = run.Players;
        for (int p = 0; p < players.Count; p++)
        {
            Player ally = players[p];
            if (ReferenceEquals(ally, me) || !ally.Creature.IsAlive || cm.IsPlayerReadyToEndTurn(ally))
            {
                continue;
            }
            if (extra != null && extra.Count > 0 && !extra.Contains(ally))
            {
                continue;
            }
            PlayerCombatState? pcs = ally.PlayerCombatState;
            if (pcs == null || pcs.Phase != PlayerTurnPhase.Play)
            {
                continue;
            }
            IReadOnlyList<CardModel> hand = pcs.Hand.Cards;
            for (int c = 0; c < hand.Count; c++)
            {
                CardModel allyCard = hand[c];
                string allyId = CardIdOf(allyCard);
                if (allyId.Length == 0 || !IsCardPlayableSafe(allyCard))
                {
                    continue;
                }
                if (FreeCostBuffTier0.Contains(allyId) && ((playing && cost >= 1 && !FreeCostBuffTier0.Contains(id)) || ending))
                {
                    Record(ally, allyCard, allyId, "resource_buff");
                    continue;
                }
                if (mineIsTier0Setup)
                {
                    continue;
                }
                bool expose = string.Equals(allyId, "EXPOSE", StringComparison.OrdinalIgnoreCase);
                bool debilitate = string.Equals(allyId, "DEBILITATE", StringComparison.OrdinalIgnoreCase);
                bool nail = string.Equals(allyId, "NAIL", StringComparison.OrdinalIgnoreCase) || string.Equals(allyId, "UPROOT", StringComparison.OrdinalIgnoreCase);
                if (mineIsAttack)
                {
                    bool debuff0 = AttackDebuffTier0.Contains(allyId);
                    bool debuff1 = AttackDebuffTier1.Contains(allyId);
                    bool attackBuff = AllyAttackBuffTier0.Contains(allyId);
                    bool vuln = IsVulnApplier(allyCard, allyId, out _);
                    if (mineIsTier1Attack)
                    {
                        if (debuff0 || attackBuff || (expose && (anyNotVulnerable || anyBlocked)))
                        {
                            Record(ally, allyCard, allyId, attackBuff ? "attack_buff" : "attack_debuff");
                        }
                        continue;
                    }
                    if (debuff0 || debuff1)
                    {
                        Record(ally, allyCard, allyId, "attack_debuff");
                        continue;
                    }
                    if (debilitate && anyDebilitateTarget)
                    {
                        Record(ally, allyCard, allyId, "attack_debuff");
                        continue;
                    }
                    if (expose && (anyNotVulnerable || anyBlocked))
                    {
                        Record(ally, allyCard, allyId, "attack_debuff");
                        continue;
                    }
                    if (attackBuff)
                    {
                        Record(ally, allyCard, allyId, "attack_buff");
                        continue;
                    }
                    if (vuln && !expose && anyNotVulnerable && (!nail || anyImpaled))
                    {
                        Record(ally, allyCard, allyId, "attack_debuff");
                        continue;
                    }
                }
                if (mineGainsBlock && AllyBlockBuffTier0.Contains(allyId))
                {
                    Record(ally, allyCard, allyId, "block_buff");
                }
                else if (mineIsPower && PowerCopyTier0.Contains(allyId))
                {
                    Record(ally, allyCard, allyId, "power_copy");
                }
                else if (ending)
                {
                    if (ResourceBuffTier0.Contains(allyId))
                    {
                        Record(ally, allyCard, allyId, "resource_buff");
                    }
                    else if (handHasBlock && AllyBlockBuffTier0.Contains(allyId))
                    {
                        Record(ally, allyCard, allyId, "block_buff");
                    }
                    else if (handHasAttack && (AttackDebuffTier0.Contains(allyId) || AttackDebuffTier1.Contains(allyId) || AllyAttackBuffTier0.Contains(allyId) || (expose && (anyNotVulnerable || anyBlocked)) || (debilitate && anyDebilitateTarget)))
                    {
                        Record(ally, allyCard, allyId, "attack_debuff");
                    }
                    else if ((allyCard.TargetType is TargetType.AnyAlly or TargetType.AllAllies)
                        && !AllyBlockBuffTier0.Contains(allyId)
                        && !AllyAttackBuffTier0.Contains(allyId)
                        && !ResourceBuffTier0.Contains(allyId))
                    {
                        Record(ally, allyCard, allyId, "ally_support");
                    }
                }
            }
        }
        if (firstCard == null || firstAlly == null || firstCardId == null || firstReason == null)
        {
            return null;
        }
        int count = matched?.Count ?? 1;
        string summary = count <= 1 || matched == null
            ? firstCard
            : count <= 3
                ? string.Join(", ", matched)
                : $"{matched[0]}, {matched[1]}, {matched[2]} +{count - 3}";
        return new CoopWaitInfo(firstAlly, firstCard, firstCardId, firstReason, fingerprint, summary, Math.Max(0, count - 1));

        void NoteEnemy(Creature enemy)
        {
            bool vulnerable = enemy.GetPowerAmount<VulnerablePower>() > 0;
            if (mineIsBully || !vulnerable)
            {
                anyNotVulnerable = true;
            }
            if (enemy.Block > 0)
            {
                anyBlocked = true;
            }
            if (vulnerable && enemy.GetPowerAmount<DebilitatePower>() <= 0)
            {
                anyDebilitateTarget = true;
            }
            if (enemy.GetPowerAmount<ImpaledPower>() > 0)
            {
                anyImpaled = true;
            }
        }

        void Record(Player ally, CardModel allyCard, string allyId, string reason)
        {
            string name = Labels.Card(allyCard);
            if (firstCard == null)
            {
                firstAlly = AllyDisplayName(ally);
                firstCard = name;
                firstCardId = allyId;
                firstReason = reason;
                matched = new List<string>(4) { name };
            }
            else if (matched != null && !matched.Contains(name))
            {
                matched.Add(name);
            }
        }
    }

    public static string FormatWaitMessage(CoopWaitInfo info, bool autoPlayHolding, int? remainingSeconds = null)
    {
        string clock = remainingSeconds.HasValue ? (Labels.Korean ? $" ({remainingSeconds.Value}초)" : $" ({remainingSeconds.Value}s)") : "";
        if (Labels.Korean)
        {
            return autoPlayHolding
                ? $"유보 중 · 아군({info.AllyName}) 손패 [{info.AllCardsSummary}] 대기{clock}"
                : $"지금 내지 마세요 · 아군({info.AllyName}) 손패: [{info.AllCardsSummary}]";
        }
        if (Labels.Chinese)
        {
            return autoPlayHolding
                ? $"暂缓执行 · 等待队友({info.AllyName})手牌 [{info.AllCardsSummary}]{clock}"
                : $"暂缓打出 · 队友({info.AllyName})手牌有 [{info.AllCardsSummary}]";
        }
        return autoPlayHolding
            ? $"HOLD · Waiting for {info.AllyName}'s [{info.AllCardsSummary}]{clock}"
            : $"HOLD · {info.AllyName} has [{info.AllCardsSummary}] in hand";
    }

    public static string FormatHoldBadge(CoopWaitInfo info)
    {
        string extra = info.ExtraCardCount > 0 ? $" +{info.ExtraCardCount}" : "";
        if (Labels.Korean)
        {
            return "유보 · " + info.CardName + extra;
        }
        if (Labels.Chinese)
        {
            return "暂缓 · " + info.CardName + extra;
        }
        return "HOLD · " + info.CardName + extra;
    }

    private static bool IsTier0Setup(string id) =>
        AttackDebuffTier0.Contains(id) || AllyAttackBuffTier0.Contains(id) || VulnSkillTier0.Contains(id)
        || AllyBlockBuffTier0.Contains(id) || ResourceBuffTier0.Contains(id) || PowerCopyTier0.Contains(id);

    private static bool IsTier1SetupAttack(string id) =>
        AttackDebuffTier1.Contains(id) || VulnAttackTier1.Contains(id) || string.Equals(id, "DEBILITATE", StringComparison.OrdinalIgnoreCase);

    private static bool IsVulnApplier(CardModel card, string id, out bool isTier0)
    {
        if (VulnSkillTier0.Contains(id))
        {
            isTier0 = true;
            return true;
        }
        if (VulnAttackTier1.Contains(id))
        {
            isTier0 = false;
            return true;
        }
        if (string.Equals(id, "MAD_SCIENCE", StringComparison.OrdinalIgnoreCase) && card.DynamicVars.ContainsKey("SappingVulnerable"))
        {
            isTier0 = card.Type != CardType.Attack;
            return true;
        }
        isTier0 = false;
        return false;
    }

    private static bool IsCardPlayableSafe(CardModel card)
    {
        try
        {
            UnplayableReason reason = default;
            AbstractModel preventer = null!;
            return card.CanPlay(ref reason, ref preventer);
        }
        catch
        {
            return false;
        }
    }

    private static int EffectiveEnergyCost(CardModel card)
    {
        try
        {
            if (card.EnergyCost.CostsX)
            {
                return 1;
            }
            return Math.Max(0, card.EnergyCost.GetWithModifiers((CostModifiers)(-1)));
        }
        catch
        {
            return Math.Max(0, card.CanonicalEnergyCost);
        }
    }

    private static string CardIdOf(CardModel card) => card.Id?.Entry ?? "";

    private static string AllyDisplayName(Player ally)
    {
        if (ally.Character?.Id != null)
        {
            string name = Labels.CharacterName(ally.Character.Id.Entry);
            if (!string.IsNullOrEmpty(name))
            {
                return name;
            }
        }
        return ally.Creature?.Name ?? "Ally";
    }

    private static ulong ComputeAlliesFingerprint(RunState run, CombatManager cm, Player me)
    {
        ulong hash = 14695981039346656037UL;
        IReadOnlyList<Player> players = run.Players;
        for (int i = 0; i < players.Count; i++)
        {
            Player ally = players[i];
            if (ReferenceEquals(ally, me))
            {
                continue;
            }
            hash = Mix(hash, ally.NetId);
            hash = Mix(hash, ally.Creature.IsAlive ? 1UL : 0UL);
            hash = Mix(hash, cm.IsPlayerReadyToEndTurn(ally) ? 1UL : 0UL);
            PlayerCombatState? pcs = ally.PlayerCombatState;
            if (pcs == null)
            {
                continue;
            }
            hash = Mix(hash, (uint)pcs.Energy);
            hash = Mix(hash, (uint)pcs.Stars);
            IReadOnlyList<CardModel> cards = pcs.Hand.Cards;
            hash = Mix(hash, (uint)cards.Count);
            for (int j = 0; j < cards.Count; j++)
            {
                hash = Mix(hash, (uint)(cards[j].Id?.Entry?.GetHashCode() ?? 0));
            }
        }
        return hash;
    }

    private static ulong Mix(ulong hash, ulong value) => (hash ^ value) * 1099511628211UL;

    private static bool IsEnemyHittable(CombatContext ctx, int enemyIndex, Creature enemy)
    {
        if (!enemy.IsAlive)
        {
            return false;
        }
        int index = ctx.AllyCount + enemyIndex;
        if (index >= 0 && index < ctx.Hittable.Count && ctx.Hittable[index] != 0)
        {
            return ctx.Hittable[index] == 1;
        }
        return enemy.IsHittable;
    }
}
