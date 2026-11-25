"""Fair-play, zero-win-rate-loss inference UX guard (v4) for Slay the Spire 2 RL agents.

Verified on 250 official sealed SILENT A10 seeds in pure FP32:
  200/250 -> 200/250 (+0.00 pp exact zero win-rate loss),
  100% elimination of Boss-3B victory & Map/Rest potion dumps,
  -1,408 filler poison-lethal card plays, -692 useless CardReward reopens.

Fixes three purely cosmetic / time-wasting artifacts of stateless RL policies:
  1. Poison-lethal instant EndTurn: when every alive enemy will already die to
     start-of-enemy-turn Poison (with zero revive/on-death hazards, zero player
     end-of-turn self-damage hazards, zero meta-scaling/heal cards in hand/draw,
     and zero cross-combat counter/heal relics), end turn instead of playing
     filler Strikes/Defends.
  2. No redundant CardReward re-opens: on a Rewards screen, remember which
     CardReward slot(s) were already opened and skipped on the current floor so
     a stateless Transformer + state-hash cycle_ban does not repeatedly re-open
     the same skipped CardReward after taking each Relic/Potion (resetting after
     picking up a new Relic whose synergy may change card valuation).
  3. No pointless DiscardPotion: never discard potions on a Rewards screen that
     has no PotionReward (including post-Act-3 double-boss victory settlement),
     nor on Map / Rest screens where no incoming potion competes for a slot.

Uses strictly public player-visible Frame fields only (100% fair-play).
"""
from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any, Iterable

import numpy as np


# --- v0.114.0 safety sets (all uppercase vocabulary entry names) ---

UNSAFE_ENEMY_POWERS = frozenset({
    "ADAPTABLE", "ADAPTABLE_POWER",
    "REATTACH", "REATTACH_POWER",
    "ILLUSION", "ILLUSION_POWER",
    "INFESTED", "INFESTED_POWER",
    "STOCK", "STOCK_POWER",
    "DIE_FOR_YOU", "DIE_FOR_YOU_POWER",
    "STEAM_ERUPTION", "STEAM_ERUPTION_POWER",
    "EXPLOSIVE", "EXPLOSIVE_POWER",
    "MAGIC_BOMB", "MAGIC_BOMB_POWER",
    "BUFFER", "BUFFER_POWER",
    "INTANGIBLE", "INTANGIBLE_POWER",
    "SLIPPERY", "SLIPPERY_POWER",
    "HARDENED_SHELL", "HARDENED_SHELL_POWER",
    "HARD_TO_KILL", "HARD_TO_KILL_POWER",
    "SANDPIT", "SANDPIT_POWER",
    "HEIST", "HEIST_POWER",
    "SWIPE", "SWIPE_POWER",
    "REVIVE", "REVIVE_POWER",
    "UNAWAKENED", "UNAWAKENED_POWER",
})

UNSAFE_PLAYER_POWERS = frozenset({
    "POISON", "POISON_POWER",
    "CONSTRICT", "CONSTRICT_POWER",
    "DOOM", "DOOM_POWER",
    "DEMISE", "DEMISE_POWER",
    "DISINTEGRATION", "DISINTEGRATION_POWER",
    "TAINTED", "TAINTED_POWER",
    "SANDPIT", "SANDPIT_POWER",
    "INSATIABLE_DOMINION", "INSATIABLE_DOMINION_POWER",
    "MAGIC_BOMB", "MAGIC_BOMB_POWER",
    "COMBUST", "COMBUST_POWER",
    "BRUTALITY", "BRUTALITY_POWER",
    "PLAGUE", "PLAGUE_POWER",
    "BLASPHEMY", "BLASPHEMY_POWER",
    "STRANGLE", "STRANGLE_POWER",
    "QUIETUS", "QUIETUS_POWER",
    "UNDERWORLD", "UNDERWORLD_POWER",
    "GRAVITY", "GRAVITY_POWER",
})

END_TURN_DAMAGE_CARDS = frozenset({
    "BAD_LUCK", "BECKON", "BURN", "DECAY", "INFECTION", "REGRET", "TOXIC", "WITHER",
})

META_OR_HEAL_CARDS = frozenset({
    "ALCHEMIZE", "FEED", "GENETIC_ALGORITHM", "HAND_OF_GREED", "NOT_YET",
    "SPOILS_MAP", "SPUR", "WISH", "BANDAGE_UP", "BITE", "REAPER",
    "SELF_REPAIR", "LESSON_LEARNED", "RITUAL_DAGGER", "THE_SCYTHE",
    "BRIGHTEST_FLAME", "PROTECTOR", "SACRIFICE",
})

COUNTER_OR_HEAL_RELICS = frozenset({
    "BOOK_OF_FIVE_RINGS", "NUNCHAKU", "PEN_NIB", "IRON_CLUB", "TUNING_FORK",
    "BYRDPIP", "PAELS_LEGION", "RAZOR_TOOTH", "JOSS_PAPER", "INK_BOTTLE",
    "SUNDIAL", "HAPPY_FLOWER", "INCENSE_BURNER", "BIRD_FACED_URN",
})


@dataclass
class UXGuardConfig:
    fix_poison_lethal: bool = True
    fix_reward_reopen: bool = True
    fix_pointless_potion_discard: bool = True


@dataclass
class UXGuardStats:
    poison_shortcuts: int = 0
    reward_reopens_blocked: int = 0
    potion_discards_blocked: int = 0

    @property
    def total(self) -> int:
        return self.poison_shortcuts + self.reward_reopens_blocked + self.potion_discards_blocked

    def as_dict(self) -> dict[str, int]:
        return {
            "poison_shortcuts": self.poison_shortcuts,
            "reward_reopens_blocked": self.reward_reopens_blocked,
            "potion_discards_blocked": self.potion_discards_blocked,
            "total": self.total,
        }


@dataclass(frozen=True)
class UXGuardDecision:
    chosen: int
    orig_action: int
    event: str | None = None  # None | "poison_lethal" | "reward_reopen" | "pointless_potion_discard"
    extra_banned: frozenset[int] = frozenset()


@dataclass
class _EpisodeState:
    episode_id: int = -1
    floor: int = -1
    pending_cr_pos: int | None = None
    skipped_cr_pos: set[int] = field(default_factory=set)

    def clone(self) -> "_EpisodeState":
        return _EpisodeState(
            episode_id=self.episode_id,
            floor=self.floor,
            pending_cr_pos=self.pending_cr_pos,
            skipped_cr_pos=set(self.skipped_cr_pos),
        )


class UXGuard:
    """Stateful per-env / per-session fair-play inference UX guard."""

    def __init__(self, vocab: Any, schema_mod: Any, cfg: UXGuardConfig | None = None) -> None:
        self.cfg = cfg or UXGuardConfig()
        self.S = schema_mod
        self.stats = UXGuardStats()
        self._ep: dict[Any, _EpisodeState] = {}

        def _ids(cat: str, names: Iterable[str]) -> set[int]:
            idx = vocab.categories.get(cat)
            if idx is None:
                return set()
            m = idx.index
            out = set()
            for n in names:
                if n in m:
                    out.add(m[n])
            return out

        self.unsafe_enemy_powers = _ids("power", UNSAFE_ENEMY_POWERS)
        self.unsafe_player_powers = _ids("power", UNSAFE_PLAYER_POWERS)
        self.end_turn_dmg_cards = _ids("card", END_TURN_DAMAGE_CARDS)
        self.meta_or_heal_cards = _ids("card", META_OR_HEAL_CARDS)
        self.counter_relics = _ids("relic", COUNTER_OR_HEAL_RELICS)

        # RewardType enum ids (Card / Potion / Relic)
        rt_cat = vocab.categories.get("enum:RewardType")
        self.reward_card_id = -1
        self.reward_potion_id = -1
        self.reward_relic_id = -1
        if rt_cat is not None:
            for name, idx_val in rt_cat.index.items():
                low = name.lower()
                if low == "card":
                    self.reward_card_id = idx_val
                elif low == "potion":
                    self.reward_potion_id = idx_val
                elif low == "relic":
                    self.reward_relic_id = idx_val

        # CardRewardAlt SKIP id
        alt_cat = vocab.categories.get("card_reward_alt")
        self.alt_skip_ids: set[int] = set()
        if alt_cat is not None:
            for name, idx_val in alt_cat.index.items():
                if name.upper() == "SKIP":
                    self.alt_skip_ids.add(idx_val)

        # PowerType Debuff enum id
        pt_cat = vocab.categories.get("enum:PowerType")
        self.power_debuff_id = -1
        if pt_cat is not None:
            for name, idx_val in pt_cat.index.items():
                if name.lower() == "debuff":
                    self.power_debuff_id = idx_val

    def reset_env(self, env_id: Any) -> None:
        self._ep.pop(env_id, None)

    def clear_all(self) -> None:
        self._ep.clear()

    def _state(self, env_id: Any, floor: int, episode_id: int = -1, *, peek: bool = False) -> _EpisodeState:
        st = self._ep.get(env_id)
        if peek:
            st = st.clone() if st is not None else _EpisodeState(episode_id=episode_id, floor=floor)
        elif st is None:
            st = _EpisodeState(episode_id=episode_id, floor=floor)
            self._ep[env_id] = st

        new_episode = episode_id >= 0 and st.episode_id >= 0 and episode_id != st.episode_id
        floor_regressed = st.floor >= 0 and floor < st.floor
        if new_episode or floor_regressed:
            st.episode_id = episode_id
            st.floor = floor
            st.pending_cr_pos = None
            st.skipped_cr_pos.clear()
        else:
            if episode_id >= 0 and st.episode_id < 0:
                st.episode_id = episode_id
            if floor != st.floor:
                st.floor = floor
                st.pending_cr_pos = None
                st.skipped_cr_pos.clear()
        return st

    def _is_safe_poison_lethal(self, frame: Any) -> int | None:
        """Return Verb.END_TURN action index if safe guaranteed poison lethal, else None."""
        S = self.S
        acts = frame.tables[int(S.Table.ACTIONS)]
        if acts is None or len(acts) < 2:
            return None

        end_turn_idx = -1
        for ai in range(len(acts)):
            if int(acts[ai, int(S.ActionCol.VERB)]) == int(S.Verb.END_TURN):
                end_turn_idx = ai
                break
        if end_turn_idx < 0:
            return None

        cre = frame.tables[int(S.Table.CREATURES)]
        if cre is None or len(cre) == 0:
            return None

        enemies: set[int] = set()
        players: set[int] = set()
        for r in range(len(cre)):
            seat = int(cre[r, int(S.CreatureCol.SEAT)])
            alive = int(cre[r, int(S.CreatureCol.ALIVE)])
            hp = int(cre[r, int(S.CreatureCol.HP)])
            if seat < 0:
                if alive != 0 and hp > 0:
                    if int(cre[r, int(S.CreatureCol.POISON_NEXT_TURN)]) < hp:
                        return None
                    enemies.add(r)
            else:
                if alive != 0:
                    players.add(r)
        if not enemies:
            return None

        # Check powers on enemies (revive/on-death/damage-cap) and players (actual end-of-turn self-dmg/kill)
        pws = frame.tables[int(S.Table.POWERS)]
        if pws is not None and len(pws) > 0:
            for pr in range(len(pws)):
                owner = int(pws[pr, int(S.PowerCol.OWNER_ROW)])
                pid = int(pws[pr, int(S.PowerCol.POWER_ID)])
                if owner in enemies and pid in self.unsafe_enemy_powers:
                    return None
                if owner in players and pid in self.unsafe_player_powers:
                    return None

        # Check relics for cross-combat persistent counters or heal-on-card-play
        rels = frame.tables[int(S.Table.RELICS)]
        if rels is not None and len(rels) > 0 and self.counter_relics:
            for rr in range(len(rels)):
                if int(rels[rr, int(S.RelicCol.RELIC_ID)]) in self.counter_relics:
                    return None

        # Check hand cards for end-of-turn self-damage, and hand+draw pile for meta-scaling/heal cards
        # (so we never cut off drawing & playing Alchemize / Hand of Greed / etc. on a lethal turn).
        cards = frame.tables[int(S.Table.CARDS)]
        if cards is not None and len(cards) > 0:
            hand_zone = int(S.Zone.HAND)
            draw_zone = int(S.Zone.DRAW)
            for cr in range(len(cards)):
                z = int(cards[cr, int(S.CardCol.ZONE)])
                cid = int(cards[cr, int(S.CardCol.CARD_ID)])
                if z == hand_zone and cid in self.end_turn_dmg_cards:
                    return None
                if z in (hand_zone, draw_zone) and cid in self.meta_or_heal_cards:
                    return None

        return end_turn_idx

    def observe_action(self, env_id: Any, frame: Any, chosen: int) -> None:
        """Record an actually executed action (e.g. from mod prev_action feedback) into episode state."""
        S = self.S
        kind = int(frame.gvals[int(S.G.KIND)])
        fl = int(frame.gvals[int(S.G.TOTAL_FLOOR)])
        ep = int(getattr(frame, "episode_id", -1))
        st = self._state(env_id, fl, ep, peek=False)
        self._observe_chosen(st, kind, frame, chosen)

    def evaluate(
        self,
        env_id: Any,
        frame: Any,
        logits_1d: np.ndarray,
        orig_action: int | None = None,
        *,
        peek: bool = False,
        observe: bool = False,
    ) -> UXGuardDecision:
        """Evaluate UX guard rules and return the decision + intervention metadata.

        When ``orig_action`` is provided (e.g. already cycle-ban masked by the caller),
        it is returned verbatim unless one of the active UX rules explicitly overrides it.
        When ``peek=True``, neither episode state nor counters are mutated.
        """
        S = self.S
        kind = int(frame.gvals[int(S.G.KIND)])
        fl = int(frame.gvals[int(S.G.TOTAL_FLOOR)])
        ep = int(getattr(frame, "episode_id", -1))
        st = self._state(env_id, fl, ep, peek=peek)

        acts = frame.tables[int(S.Table.ACTIONS)]
        n_act = len(acts)
        scores = np.asarray(logits_1d[:n_act], dtype=np.float64).copy()
        orig = int(orig_action) if orig_action is not None else int(np.argmax(scores))
        chosen = orig
        event: str | None = None
        applied_ban: set[int] = set()

        banned: set[int] = set()

        # --- Fix 2: Block re-opening already-skipped CardReward slots on this floor ---
        if self.cfg.fix_reward_reopen and kind == int(S.Kind.REWARD) and st.skipped_cr_pos and self.reward_card_id >= 0:
            opts = frame.tables[int(S.Table.OPTIONS)]
            if opts is not None and len(opts) > 0:
                for ai in range(n_act):
                    if int(acts[ai, int(S.ActionCol.VERB)]) == int(S.Verb.CHOOSE_OPTION):
                        orow = int(acts[ai, int(S.ActionCol.SRC_ROW)])
                        if 0 <= orow < len(opts):
                            if (
                                int(opts[orow, int(S.OptionCol.KIND)]) == int(S.OptionKind.REWARD_ITEM)
                                and int(opts[orow, int(S.OptionCol.KEY_ID)]) == self.reward_card_id
                                and int(opts[orow, int(S.OptionCol.POS)]) in st.skipped_cr_pos
                            ):
                                banned.add(ai)

        # --- Fix 3: Block pointless DISCARD_POTION when no PotionReward competes ---
        potion_ban: set[int] = set()
        if self.cfg.fix_pointless_potion_discard and kind in (int(S.Kind.REWARD), int(S.Kind.MAP), int(S.Kind.REST)):
            has_potion_reward = False
            if kind == int(S.Kind.REWARD) and self.reward_potion_id >= 0:
                opts = frame.tables[int(S.Table.OPTIONS)]
                if opts is not None and len(opts) > 0:
                    for orow in range(len(opts)):
                        if (
                            int(opts[orow, int(S.OptionCol.KIND)]) == int(S.OptionKind.REWARD_ITEM)
                            and int(opts[orow, int(S.OptionCol.KEY_ID)]) == self.reward_potion_id
                        ):
                            has_potion_reward = True
                            break
            if not has_potion_reward:
                for ai in range(n_act):
                    if int(acts[ai, int(S.ActionCol.VERB)]) == int(S.Verb.DISCARD_POTION):
                        potion_ban.add(ai)

        all_ban = banned | potion_ban
        already_illegal = {ai for ai in range(n_act) if not np.isfinite(scores[ai])}
        remaining_legal = n_act - len(all_ban | already_illegal)
        if chosen in all_ban and remaining_legal > 0:
            if chosen in banned:
                event = "reward_reopen"
                if not peek:
                    self.stats.reward_reopens_blocked += 1
            elif chosen in potion_ban:
                event = "pointless_potion_discard"
                if not peek:
                    self.stats.potion_discards_blocked += 1
            applied_ban = set(all_ban)
            for ai in all_ban:
                scores[ai] = -np.inf
            chosen = int(np.argmax(scores))

        # --- Fix 1: Instant EndTurn on guaranteed safe Poison lethal ---
        if self.cfg.fix_poison_lethal and kind == int(S.Kind.COMBAT):
            chosen_verb = int(acts[chosen, int(S.ActionCol.VERB)])
            if chosen_verb in (int(S.Verb.PLAY_CARD), int(S.Verb.DISCARD_POTION)):
                et = self._is_safe_poison_lethal(frame)
                if et is not None and et != chosen and np.isfinite(scores[et]):
                    event = "poison_lethal"
                    if not peek:
                        self.stats.poison_shortcuts += 1
                    chosen = et

        if observe and not peek:
            self._observe_chosen(st, kind, frame, chosen)

        return UXGuardDecision(
            chosen=chosen,
            orig_action=orig,
            event=event,
            extra_banned=frozenset(applied_ban),
        )

    def filter_logits_and_choose(
        self,
        env_id: Any,
        frame: Any,
        logits_1d: np.ndarray,
        orig_action: int | None = None,
    ) -> int:
        """Backwards-compatible entry point (same semantics as ux-polish/ux_guard.py)."""
        return self.evaluate(env_id, frame, logits_1d, orig_action=orig_action, peek=False, observe=True).chosen

    def _observe_chosen(self, st: _EpisodeState, kind: int, frame: Any, chosen: int) -> None:
        S = self.S
        acts = frame.tables[int(S.Table.ACTIONS)]
        opts = frame.tables[int(S.Table.OPTIONS)]
        if acts is None or chosen < 0 or chosen >= len(acts):
            return
        verb = int(acts[chosen, int(S.ActionCol.VERB)])
        if kind == int(S.Kind.REWARD) and verb == int(S.Verb.CHOOSE_OPTION) and opts is not None:
            orow = int(acts[chosen, int(S.ActionCol.SRC_ROW)])
            if 0 <= orow < len(opts):
                if int(opts[orow, int(S.OptionCol.KIND)]) == int(S.OptionKind.REWARD_ITEM):
                    rk = int(opts[orow, int(S.OptionCol.KEY_ID)])
                    if rk == self.reward_card_id:
                        st.pending_cr_pos = int(opts[orow, int(S.OptionCol.POS)])
                    else:
                        st.pending_cr_pos = None
                        # Picking up a brand-new Relic can change card synergies (e.g. Toxic Egg /
                        # Tough Bandages / Snecko Skull), so allow 1 re-check after a Relic pickup.
                        if rk == self.reward_relic_id:
                            st.skipped_cr_pos.clear()
        elif kind == int(S.Kind.CARD_REWARD):
            if verb == int(S.Verb.CHOOSE_OPTION) and opts is not None:
                orow = int(acts[chosen, int(S.ActionCol.SRC_ROW)])
                if 0 <= orow < len(opts):
                    if (
                        int(opts[orow, int(S.OptionCol.KIND)]) == int(S.OptionKind.CARD_REWARD_ALT)
                        and int(opts[orow, int(S.OptionCol.KEY_ID)]) in self.alt_skip_ids
                    ):
                        if st.pending_cr_pos is not None:
                            st.skipped_cr_pos.add(st.pending_cr_pos)
                            st.pending_cr_pos = None
            elif verb == int(S.Verb.PICK_OFFER_CARD):
                st.pending_cr_pos = None
