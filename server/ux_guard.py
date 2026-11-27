"""Fair-play, zero-win-rate-loss inference UX guard (v5) for Slay the Spire 2 RL agents.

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
  3. No pointless DiscardPotion (strictly player-visible Frame fields only):
     - REWARD: only allowed when a PotionReward is offered (and belt is full if
       seat info is present, and player does not own Sozu).
     - MAP / REST: never allowed.
     - SHOP: only allowed when the potion belt is full AND the shop has at least
       one stocked & affordable potion for sale (and no Sozu); potions bought
       during the current shop visit are never allowed to be discarded during
       that shop visit.
     - EVENT: never allowed on post-victory events (THE_ARCHITECT) or finished
       event pages; otherwise only allowed when the potion belt is full (and no
       Sozu) AND at least one clickable event option grants a potion.
     - COMBAT: never allowed.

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

# Post-victory events (AbstractRoom.IsVictoryRoom in sts2.dll v0.114.0)
POST_VICTORY_EVENTS = frozenset({
    "THE_ARCHITECT",
})

# Exhaustive STS2 v0.114.0 event option keys whose immediate effect grants a potion
# (audited across all 74 EventModel subclasses in sts2.dll; excludes combat/minigame
# options that only yield a PotionReward later on a dedicated REWARD screen).
EVENT_POTION_OPTION_KEYS = frozenset({
    "DROWNING_BEACON.pages.INITIAL.options.BOTTLE",
    "ENDLESS_CONVEYOR.pages.ALL.options.SUSPICIOUS_CONDIMENT",
    "POTION_COURIER.pages.INITIAL.options.GRAB_POTIONS",
    "POTION_COURIER.pages.INITIAL.options.RANSACK",
    "THE_LEGENDS_WERE_TRUE.pages.INITIAL.options.SLOWLY_FIND_AN_EXIT",
    "WAR_HISTORIAN_REPY.pages.INITIAL.options.UNLOCK_CHEST",
    "WELLSPRING.pages.INITIAL.options.BOTTLE",
    "WHISPERING_HOLLOW.pages.INITIAL.options.GOLD",
    "WUPPY_IN_TROUBLE.pages.INITIAL.options.IGNORE",
})

# Relics whose AfterObtained() grants potion(s) (used for Ancient RELIC_OPTION offers)
POTION_GRANTING_RELICS = frozenset({
    "ALCHEMICAL_COFFER",
    "CAULDRON",
    "LOST_COFFER",
    "NEOWS_SACRIFICE",
    "PHIAL_HOLSTER",
})

# Relics that block procuring potions (Hook.ShouldProcurePotion == false)
NO_POTION_PROCURE_RELICS = frozenset({
    "SOZU",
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
    # Granular breakdown of potion_discards_blocked (sum == potion_discards_blocked)
    potion_reward: int = 0
    potion_map: int = 0
    potion_rest: int = 0
    potion_shop_no_buy: int = 0
    potion_shop_bought_here: int = 0
    potion_event_post_victory: int = 0
    potion_event_no_potion: int = 0
    potion_combat: int = 0

    @property
    def total(self) -> int:
        return self.poison_shortcuts + self.reward_reopens_blocked + self.potion_discards_blocked

    def record_potion_block(self, reason: str) -> None:
        self.potion_discards_blocked += 1
        if reason == "reward":
            self.potion_reward += 1
        elif reason == "map":
            self.potion_map += 1
        elif reason == "rest":
            self.potion_rest += 1
        elif reason == "shop_no_buy":
            self.potion_shop_no_buy += 1
        elif reason == "shop_bought_here":
            self.potion_shop_bought_here += 1
        elif reason == "event_post_victory":
            self.potion_event_post_victory += 1
        elif reason == "event_no_potion":
            self.potion_event_no_potion += 1
        elif reason == "combat":
            self.potion_combat += 1

    def as_dict(self) -> dict[str, Any]:
        return {
            "poison_shortcuts": self.poison_shortcuts,
            "reward_reopens_blocked": self.reward_reopens_blocked,
            "potion_discards_blocked": self.potion_discards_blocked,
            "potion_breakdown": {
                "reward": self.potion_reward,
                "map": self.potion_map,
                "rest": self.potion_rest,
                "shop_no_buy": self.potion_shop_no_buy,
                "shop_bought_here": self.potion_shop_bought_here,
                "event_post_victory": self.potion_event_post_victory,
                "event_no_potion": self.potion_event_no_potion,
                "combat": self.potion_combat,
            },
            "total": self.total,
        }


@dataclass(frozen=True)
class UXGuardDecision:
    chosen: int
    orig_action: int
    event: str | None = None  # None | "poison_lethal" | "reward_reopen" | "pointless_potion_discard"
    extra_banned: frozenset[int] = frozenset()
    reason: str | None = None  # Sub-reason for pointless_potion_discard


@dataclass
class _EpisodeState:
    episode_id: int = -1
    floor: int = -1
    pending_cr_pos: int | None = None
    skipped_cr_pos: set[int] = field(default_factory=set)
    # Current shop visit tracking (cleared on episode/floor change or leaving to MAP):
    # maps potion slot index -> potion_id for potions bought during this shop visit.
    shop_bought_slots: dict[int, int] = field(default_factory=dict)
    shop_pending_buy_pre_slots: dict[int, int] | None = None
    shop_pending_buy_pid: int = -1

    def clone(self) -> "_EpisodeState":
        return _EpisodeState(
            episode_id=self.episode_id,
            floor=self.floor,
            pending_cr_pos=self.pending_cr_pos,
            skipped_cr_pos=set(self.skipped_cr_pos),
            shop_bought_slots=dict(self.shop_bought_slots),
            shop_pending_buy_pre_slots=(
                dict(self.shop_pending_buy_pre_slots)
                if self.shop_pending_buy_pre_slots is not None
                else None
            ),
            shop_pending_buy_pid=self.shop_pending_buy_pid,
        )

    def clear_floor_state(self) -> None:
        self.pending_cr_pos = None
        self.skipped_cr_pos.clear()
        self.shop_bought_slots.clear()
        self.shop_pending_buy_pre_slots = None
        self.shop_pending_buy_pid = -1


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
        self.post_victory_events = _ids("event", POST_VICTORY_EVENTS)
        self.event_potion_option_keys = _ids("event_option_key", EVENT_POTION_OPTION_KEYS)
        self.potion_granting_relics = _ids("relic", POTION_GRANTING_RELICS)
        self.no_potion_procure_relics = _ids("relic", NO_POTION_PROCURE_RELICS)

        # ShopSection POTION id
        ss_cat = vocab.categories.get("shop_section")
        self.shop_potion_section_id = -1
        if ss_cat is not None:
            for name, idx_val in ss_cat.index.items():
                if name.upper() == "POTION":
                    self.shop_potion_section_id = idx_val
                    break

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
            st.clear_floor_state()
        else:
            if episode_id >= 0 and st.episode_id < 0:
                st.episode_id = episode_id
            if floor != st.floor:
                st.floor = floor
                st.clear_floor_state()
        return st

    def _acting_seat(self, frame: Any) -> int:
        seat = int(frame.gvals[int(self.S.G.ACTING_SEAT)])
        return seat if seat >= 0 else 0

    def _owned_potions_and_slots(self, frame: Any) -> tuple[dict[int, int], int]:
        """Return ``({slot_idx: potion_id}, potion_slots)`` for acting seat from public Frame tables.

        ``potion_slots`` is ``-1`` when ``Table.SEATS`` is absent (e.g. minimal mock frames).
        """
        S = self.S
        seat = self._acting_seat(frame)
        slots = -1
        seats = frame.tables[int(S.Table.SEATS)]
        if seats is not None and len(seats) > 0:
            srow = seats[min(seat, len(seats) - 1)]
            slots = int(srow[int(S.SeatCol.POTION_SLOTS)])

        owned: dict[int, int] = {}
        pots = frame.tables[int(S.Table.POTIONS)]
        if pots is not None and len(pots) > 0:
            owned_zone = int(S.ItemZone.OWNED)
            for r in range(len(pots)):
                if int(pots[r, int(S.PotionCol.ZONE)]) == owned_zone and int(pots[r, int(S.PotionCol.SEAT)]) == seat:
                    slot_idx = int(pots[r, int(S.PotionCol.SLOT)])
                    pid = int(pots[r, int(S.PotionCol.POTION_ID)])
                    owned[slot_idx] = pid
        return owned, slots

    def _has_no_potion_procure_relic(self, frame: Any) -> bool:
        """True if acting seat owns a relic that forbids procuring potions (e.g. Sozu)."""
        if not self.no_potion_procure_relics:
            return False
        S = self.S
        rels = frame.tables[int(S.Table.RELICS)]
        if rels is None or len(rels) == 0:
            return False
        seat = self._acting_seat(frame)
        owned_zone = int(S.ItemZone.OWNED)
        for rr in range(len(rels)):
            if (
                int(rels[rr, int(S.RelicCol.ZONE)]) == owned_zone
                and int(rels[rr, int(S.RelicCol.SEAT)]) == seat
                and int(rels[rr, int(S.RelicCol.RELIC_ID)]) in self.no_potion_procure_relics
            ):
                return True
        return False

    def _sync_shop_state(self, st: _EpisodeState, kind: int, owned_by_slot: dict[int, int]) -> None:
        """Reconcile shop-bought potion slots against current owned potions."""
        S = self.S
        if kind == int(S.Kind.MAP):
            st.shop_bought_slots.clear()
            st.shop_pending_buy_pre_slots = None
            st.shop_pending_buy_pid = -1
            return

        if st.shop_pending_buy_pre_slots is not None:
            pre = st.shop_pending_buy_pre_slots
            new_slots = {s: pid for s, pid in owned_by_slot.items() if s not in pre}
            if new_slots:
                matched = {s: pid for s, pid in new_slots.items() if pid == st.shop_pending_buy_pid}
                for s, pid in (matched if matched else new_slots).items():
                    st.shop_bought_slots[s] = pid
            st.shop_pending_buy_pre_slots = None
            st.shop_pending_buy_pid = -1

        if st.shop_bought_slots:
            stale = [s for s, pid in st.shop_bought_slots.items() if owned_by_slot.get(s) != pid]
            for s in stale:
                del st.shop_bought_slots[s]

    def _shop_has_affordable_potion(self, frame: Any) -> bool:
        """True iff the current SHOP frame has at least one stocked & affordable potion entry."""
        S = self.S
        opts = frame.tables[int(S.Table.OPTIONS)]
        if opts is None or len(opts) == 0:
            return False
        shop_entry_kind = int(S.OptionKind.SHOP_ENTRY)
        potions_table = int(S.Table.POTIONS)
        need_flags = int(S.OptionFlag.STOCKED) | int(S.OptionFlag.AFFORDABLE)
        for orow in range(len(opts)):
            if int(opts[orow, int(S.OptionCol.KIND)]) != shop_entry_kind:
                continue
            is_potion = (
                (self.shop_potion_section_id >= 0 and int(opts[orow, int(S.OptionCol.KEY_ID)]) == self.shop_potion_section_id)
                or int(opts[orow, int(S.OptionCol.REF_TABLE)]) == potions_table
            )
            if not is_potion:
                continue
            flags = int(opts[orow, int(S.OptionCol.FLAGS)])
            if (flags & need_flags) == need_flags:
                return True
        return False

    def _event_has_potion_option(self, frame: Any) -> bool:
        """True iff any clickable (unlocked, non-proceed) EVENT option on ``frame`` grants a potion."""
        S = self.S
        opts = frame.tables[int(S.Table.OPTIONS)]
        if opts is None or len(opts) == 0:
            return False

        # Identify which option rows are actually clickable via Verb.CHOOSE_OPTION when actions exist
        acts = frame.tables[int(S.Table.ACTIONS)]
        clickable_rows: set[int] | None = None
        if acts is not None and len(acts) > 0:
            choose_verb = int(S.Verb.CHOOSE_OPTION)
            rows = {
                int(acts[ai, int(S.ActionCol.SRC_ROW)])
                for ai in range(len(acts))
                if int(acts[ai, int(S.ActionCol.VERB)]) == choose_verb
            }
            if rows:
                clickable_rows = rows

        ev_opt_kind = int(S.OptionKind.EVENT_OPTION)
        skip_flags = int(S.OptionFlag.LOCKED) | int(S.OptionFlag.IS_PROCEED)
        relics_table = int(S.Table.RELICS)
        rels = frame.tables[int(S.Table.RELICS)]
        refs = frame.tables[int(S.Table.REFS)]
        ref_cat_relic = int(S.RefCategory.RELIC)

        for orow in range(len(opts)):
            if int(opts[orow, int(S.OptionCol.KIND)]) != ev_opt_kind:
                continue
            if clickable_rows is not None and orow not in clickable_rows:
                continue
            if (int(opts[orow, int(S.OptionCol.FLAGS)]) & skip_flags) != 0:
                continue
            # 1) Direct audited potion-granting event option key
            if int(opts[orow, int(S.OptionCol.KEY_ID)]) in self.event_potion_option_keys:
                return True
            # 2) Ancient / event relic option offering a potion-granting relic
            if self.potion_granting_relics:
                if (
                    int(opts[orow, int(S.OptionCol.REF_TABLE)]) == relics_table
                    and rels is not None
                ):
                    rrow = int(opts[orow, int(S.OptionCol.REF_ROW)])
                    if 0 <= rrow < len(rels) and int(rels[rrow, int(S.RelicCol.RELIC_ID)]) in self.potion_granting_relics:
                        return True
                if refs is not None and len(refs) > 0:
                    roff = int(opts[orow, int(S.OptionCol.REF_OFF)])
                    rcnt = int(opts[orow, int(S.OptionCol.REF_CNT)])
                    if roff >= 0 and rcnt > 0:
                        for ri in range(roff, min(roff + rcnt, len(refs))):
                            if (
                                int(refs[ri, int(S.RefCol.CATEGORY)]) == ref_cat_relic
                                and int(refs[ri, int(S.RefCol.VOCAB_ID)]) in self.potion_granting_relics
                            ):
                                return True
        return False

    def _potion_discard_bans(
        self,
        st: _EpisodeState,
        kind: int,
        frame: Any,
        acts: np.ndarray,
        owned_by_slot: dict[int, int],
        slots: int,
    ) -> dict[int, str]:
        """Return ``{action_row: reason}`` for every pointless ``Verb.DISCARD_POTION`` action on ``frame``."""
        S = self.S
        discard_verb = int(S.Verb.DISCARD_POTION)
        discard_rows = [ai for ai in range(len(acts)) if int(acts[ai, int(S.ActionCol.VERB)]) == discard_verb]
        if not discard_rows:
            return {}

        has_sozu = self._has_no_potion_procure_relic(frame)
        # When SEATS is present (slots > 0), belt_full is exact; when SEATS is absent (slots < 0),
        # REWARD preserves backwards-compatible behavior with minimal mock frames, while SHOP/EVENT
        # require an explicit full belt.
        belt_full_strict = slots > 0 and len(owned_by_slot) >= slots
        belt_not_full = slots > 0 and len(owned_by_slot) < slots

        # --- COMBAT: never allow DISCARD_POTION ---
        if kind == int(S.Kind.COMBAT):
            return {ai: "combat" for ai in discard_rows}

        # --- MAP / REST: never allow DISCARD_POTION ---
        if kind == int(S.Kind.MAP):
            return {ai: "map" for ai in discard_rows}
        if kind == int(S.Kind.REST):
            return {ai: "rest" for ai in discard_rows}

        # --- REWARD: only allowed when a PotionReward is offered (and belt full if known, no Sozu) ---
        if kind == int(S.Kind.REWARD):
            has_potion_reward = False
            if self.reward_potion_id >= 0:
                opts = frame.tables[int(S.Table.OPTIONS)]
                if opts is not None and len(opts) > 0:
                    rew_kind = int(S.OptionKind.REWARD_ITEM)
                    for orow in range(len(opts)):
                        if (
                            int(opts[orow, int(S.OptionCol.KIND)]) == rew_kind
                            and int(opts[orow, int(S.OptionCol.KEY_ID)]) == self.reward_potion_id
                        ):
                            has_potion_reward = True
                            break
            if not has_potion_reward or belt_not_full or has_sozu:
                return {ai: "reward" for ai in discard_rows}
            return {}

        # --- SHOP: only allowed if belt full & shop has stocked+affordable potion (no Sozu);
        #     potions bought during THIS shop visit are never allowed to be discarded here. ---
        if kind == int(S.Kind.SHOP):
            can_buy_potion = belt_full_strict and (not has_sozu) and self._shop_has_affordable_potion(frame)
            pots = frame.tables[int(S.Table.POTIONS)]
            bans: dict[int, str] = {}
            for ai in discard_rows:
                slot_idx = -1
                if pots is not None:
                    prow = int(acts[ai, int(S.ActionCol.SRC_ROW)])
                    if 0 <= prow < len(pots):
                        slot_idx = int(pots[prow, int(S.PotionCol.SLOT)])
                if slot_idx in st.shop_bought_slots:
                    bans[ai] = "shop_bought_here"
                elif not can_buy_potion:
                    bans[ai] = "shop_no_buy"
            return bans

        # --- EVENT: never allowed on post-victory events (THE_ARCHITECT) or finished pages;
        #     otherwise only allowed if belt full (no Sozu) & an unlocked option grants a potion. ---
        if kind == int(S.Kind.EVENT):
            event_id = int(frame.gvals[int(S.G.EVENT_ID)])
            if event_id in self.post_victory_events:
                return {ai: "event_post_victory" for ai in discard_rows}
            ev_flags = int(frame.gvals[int(S.G.EVENT_FLAGS)])
            if (ev_flags & int(S.EventFlag.FINISHED)) != 0:
                return {ai: "event_no_potion" for ai in discard_rows}
            if not belt_full_strict or has_sozu or not self._event_has_potion_option(frame):
                return {ai: "event_no_potion" for ai in discard_rows}
            return {}

        return {}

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
        owned_by_slot, _ = self._owned_potions_and_slots(frame)
        self._sync_shop_state(st, kind, owned_by_slot)
        self._observe_chosen(st, kind, frame, chosen, owned_by_slot=owned_by_slot)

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
        owned_by_slot, slots = self._owned_potions_and_slots(frame)
        self._sync_shop_state(st, kind, owned_by_slot)

        acts = frame.tables[int(S.Table.ACTIONS)]
        n_act = len(acts)
        scores = np.asarray(logits_1d[:n_act], dtype=np.float64).copy()
        orig = int(orig_action) if orig_action is not None else int(np.argmax(scores))
        chosen = orig
        event: str | None = None
        reason: str | None = None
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

        # --- Fix 3: Block pointless DISCARD_POTION (REWARD / MAP / REST / SHOP / EVENT / COMBAT) ---
        potion_ban_reasons: dict[int, str] = {}
        if self.cfg.fix_pointless_potion_discard:
            potion_ban_reasons = self._potion_discard_bans(st, kind, frame, acts, owned_by_slot, slots)
        potion_ban = set(potion_ban_reasons.keys())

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
                reason = potion_ban_reasons[chosen]
                if not peek:
                    self.stats.record_potion_block(reason)
            applied_ban = set(all_ban)
            for ai in all_ban:
                scores[ai] = -np.inf
            chosen = int(np.argmax(scores))

        # --- Fix 1: Instant EndTurn on guaranteed safe Poison lethal ---
        if event is None and self.cfg.fix_poison_lethal and kind == int(S.Kind.COMBAT):
            chosen_verb = int(acts[chosen, int(S.ActionCol.VERB)])
            if chosen_verb in (int(S.Verb.PLAY_CARD), int(S.Verb.DISCARD_POTION)):
                et = self._is_safe_poison_lethal(frame)
                if et is not None and et != chosen and np.isfinite(scores[et]):
                    event = "poison_lethal"
                    if not peek:
                        self.stats.poison_shortcuts += 1
                    chosen = et

        if observe and not peek:
            self._observe_chosen(st, kind, frame, chosen, owned_by_slot=owned_by_slot)

        return UXGuardDecision(
            chosen=chosen,
            orig_action=orig,
            event=event,
            extra_banned=frozenset(applied_ban),
            reason=reason,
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

    def _observe_chosen(
        self,
        st: _EpisodeState,
        kind: int,
        frame: Any,
        chosen: int,
        *,
        owned_by_slot: dict[int, int] | None = None,
    ) -> None:
        S = self.S
        acts = frame.tables[int(S.Table.ACTIONS)]
        opts = frame.tables[int(S.Table.OPTIONS)]
        if acts is None or chosen < 0 or chosen >= len(acts):
            return
        verb = int(acts[chosen, int(S.ActionCol.VERB)])
        if kind == int(S.Kind.SHOP) and verb == int(S.Verb.CHOOSE_OPTION) and opts is not None:
            orow = int(acts[chosen, int(S.ActionCol.SRC_ROW)])
            if 0 <= orow < len(opts) and int(opts[orow, int(S.OptionCol.KIND)]) == int(S.OptionKind.SHOP_ENTRY):
                is_potion = (
                    (self.shop_potion_section_id >= 0 and int(opts[orow, int(S.OptionCol.KEY_ID)]) == self.shop_potion_section_id)
                    or int(opts[orow, int(S.OptionCol.REF_TABLE)]) == int(S.Table.POTIONS)
                )
                if is_potion:
                    if owned_by_slot is None:
                        owned_by_slot, _ = self._owned_potions_and_slots(frame)
                    st.shop_pending_buy_pre_slots = dict(owned_by_slot)
                    pid = -1
                    pots = frame.tables[int(S.Table.POTIONS)]
                    if pots is not None and int(opts[orow, int(S.OptionCol.REF_TABLE)]) == int(S.Table.POTIONS):
                        prow = int(opts[orow, int(S.OptionCol.REF_ROW)])
                        if 0 <= prow < len(pots):
                            pid = int(pots[prow, int(S.PotionCol.POTION_ID)])
                    st.shop_pending_buy_pid = pid
        elif kind == int(S.Kind.REWARD) and verb == int(S.Verb.CHOOSE_OPTION) and opts is not None:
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
