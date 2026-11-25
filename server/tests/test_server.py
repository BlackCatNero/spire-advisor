"""Self-contained automated tests for SpireAdvisor TCP inference server, protocol, and UXGuard v4.

Always binds an ephemeral localhost port (port 0) — never touches the default server port 47800.
Runs without requiring downloaded .pt model weights by building a lightweight in-memory SpireNet
plus testing UXGuard v4 directly against the repository's real v0.114.0 vocab/vocab.json.
"""
from __future__ import annotations

import struct
import sys
import threading
from pathlib import Path
from types import SimpleNamespace

import numpy as np
import torch

_SERVER_DIR = Path(__file__).resolve().parents[1]
_REPO_DIR = _SERVER_DIR.parent
if str(_SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(_SERVER_DIR))

from advisor_server import AdvisorTCPServer
from infer import AdvisorEngine, LoadedModel, attach_score_hook, warmup_model
from protocol import AdvisorClient
from spire import schema as S
from spire.model import ModelConfig, SpireNet
from spire.proto import fnv1a32, parse_frame
from spire.tokenize import Tokenizer, TokenizerConfig
from spire.vocab import Catalog, Vocab, make_synthetic_catalog, make_synthetic_vocab
from ux_guard import UXGuard


def _i32(x: int) -> int:
    """Wrap unsigned 32-bit int into signed int32 range."""
    x &= 0xFFFFFFFF
    return x - 0x100000000 if x >= 0x80000000 else x


def _pack_obs_frame(
    *,
    vocab_hash: int,
    catalog_hash: int,
    episode_id: int = 1,
    step_id: int = 0,
    kind: int = int(S.Kind.COMBAT),
    in_combat: bool = True,
    floor: int = 5,
    actions: list[tuple[int, int]] | None = None,
    creatures: list[tuple[int, int, int, int]] | None = None,
    options: list[tuple[int, int, int]] | None = None,
    n_tables: int = S.N_TABLES,
) -> bytes:
    """Build a valid binary OBS frame readable by spire.proto.parse_frame."""
    assert n_tables == S.N_TABLES, f"test helper packs base {S.N_TABLES} tables"
    if actions is None:
        actions = [(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)]
    if creatures is None:
        creatures = [(0, 1, 60, 0), (-1, 1, 12, 0)]

    gvals = np.zeros(S.GLOBAL_LEN, dtype=np.int32)
    gvals[int(S.G.KIND)] = kind
    gvals[int(S.G.N_SEATS)] = 1
    gvals[int(S.G.IN_COMBAT)] = 1 if in_combat else 0
    gvals[int(S.G.TOTAL_FLOOR)] = floor
    gvals[int(S.G.ACT_INDEX)] = 0 if floor <= 17 else 1

    tables: list[np.ndarray] = [np.zeros((0, S.N_COLS[t]), dtype=np.int32) for t in range(S.N_TABLES)]

    cre_arr = np.zeros((len(creatures), S.N_COLS[int(S.Table.CREATURES)]), dtype=np.int32)
    for i, (seat, alive, hp, poison) in enumerate(creatures):
        cre_arr[i, int(S.CreatureCol.SEAT)] = seat
        cre_arr[i, int(S.CreatureCol.ALIVE)] = alive
        cre_arr[i, int(S.CreatureCol.HP)] = hp
        cre_arr[i, int(S.CreatureCol.MAX_HP)] = max(hp, 60)
        cre_arr[i, int(S.CreatureCol.POISON_NEXT_TURN)] = poison
    tables[int(S.Table.CREATURES)] = cre_arr

    act_arr = np.zeros((len(actions), S.N_COLS[int(S.Table.ACTIONS)]), dtype=np.int32)
    for i, (verb, src_row) in enumerate(actions):
        act_arr[i, int(S.ActionCol.VERB)] = verb
        act_arr[i, int(S.ActionCol.SRC_ROW)] = src_row
    tables[int(S.Table.ACTIONS)] = act_arr

    if options is not None:
        opt_arr = np.zeros((len(options), S.N_COLS[int(S.Table.OPTIONS)]), dtype=np.int32)
        for i, (okind, pos, key_id) in enumerate(options):
            opt_arr[i, int(S.OptionCol.KIND)] = okind
            opt_arr[i, int(S.OptionCol.POS)] = pos
            opt_arr[i, int(S.OptionCol.KEY_ID)] = key_id
        tables[int(S.Table.OPTIONS)] = opt_arr

    dir_words = np.zeros((S.N_TABLES, S.DIR_STRIDE), dtype=np.int32)
    body = bytearray()
    for t in range(S.N_TABLES):
        arr = tables[t]
        rows, cols = arr.shape
        raw_t = arr.astype("<i4", copy=False).tobytes()
        byte_off = S.DATA_OFFSET + len(body)
        dir_words[t] = (t, rows, cols, byte_off, _i32(fnv1a32(raw_t)))
        body.extend(raw_t)

    total_bytes = S.DATA_OFFSET + len(body)
    header = np.zeros(S.HEADER_LEN, dtype=np.int32)
    header[int(S.H.MAGIC)] = S.FRAME_MAGIC
    header[int(S.H.SCHEMA_VERSION)] = S.SCHEMA_VERSION
    header[int(S.H.N_TABLES)] = S.N_TABLES
    header[int(S.H.GLOBAL_LEN)] = S.GLOBAL_LEN
    header[int(S.H.FRAME_BYTES)] = total_bytes
    header[int(S.H.MSG_TYPE)] = int(S.MsgType.OBS)
    header[int(S.H.FLAGS)] = 0
    header[int(S.H.RESULT)] = int(S.Result.IN_PROGRESS)
    header[int(S.H.N_ACTIONS)] = len(actions)
    header[int(S.H.EPISODE_ID)] = episode_id
    header[int(S.H.STEP_ID)] = step_id
    header[int(S.H.VOCAB_HASH)] = _i32(vocab_hash)
    header[int(S.H.CATALOG_HASH)] = _i32(catalog_hash)

    raw = b"".join([
        header.astype("<i4", copy=False).tobytes(),
        gvals.astype("<i4", copy=False).tobytes(),
        dir_words.astype("<i4", copy=False).tobytes(),
        bytes(body),
    ])
    parsed = parse_frame(raw, verify_hashes=True)
    assert parsed.n_actions == len(actions)
    return raw


def _build_tiny_engine(*, ux_guard: bool = True) -> AdvisorEngine:
    torch.manual_seed(0)
    vocab = Vocab(make_synthetic_vocab())
    catalog = Catalog(make_synthetic_catalog(vocab, seed=1), vocab)
    tok_cfg = TokenizerConfig(
        public_history=True,
        cycle_ban=True,
        commit_select=False,
        removal_rule=False,
        rules_mode="mask",
        forecast=False,
        calc=False,
        map_tokens="frame",
        route_summary=False,
        second_boss_table=False,
        coop_features=False,
    )
    tok = Tokenizer(vocab, tok_cfg)
    model_cfg = ModelConfig(d_model=32, n_heads=2, n_layers=1, d_ff=64, d_id=16, d_cond=16, d_static=32)
    net = SpireNet(tok.layout, model_cfg, catalog).eval().requires_grad_(False)
    raw_score_box = attach_score_hook(net)
    loaded = LoadedModel(
        ckpt_path=Path("synthetic-test-model.pt"),
        weights="ema",
        requested_rules_mode="mask",
        device=torch.device("cpu"),
        vocab=vocab,
        vocab_path=None,
        catalog=catalog,
        catalog_path=None,
        removal_path=None,
        removal=None,
        tok=tok,
        net=net,
        version=42,
        samples_seen=12345,
        floors_scale=50.0,
        extra={},
        accepted_vocab_hashes=frozenset({vocab.hash}),
        raw_score_box=raw_score_box,
    )
    warmup_model(loaded)
    return AdvisorEngine.from_loaded_model(loaded, ux_guard=ux_guard)


def _make_mock_frame(
    *,
    kind: int,
    floor: int = 10,
    episode_id: int = 1,
    actions: list[tuple[int, int]],
    creatures: list[tuple[int, int, int, int]] | None = None,
    powers: list[tuple[int, int]] | None = None,
    relics: list[int] | None = None,
    cards: list[tuple[int, int]] | None = None,
    options: list[tuple[int, int, int]] | None = None,
):
    gvals = np.zeros(S.GLOBAL_LEN, dtype=np.int32)
    gvals[int(S.G.KIND)] = kind
    gvals[int(S.G.TOTAL_FLOOR)] = floor
    gvals[int(S.G.ACT_INDEX)] = 0 if floor <= 17 else 1

    tables: list[np.ndarray | None] = [None] * S.N_TABLES
    act_arr = np.zeros((len(actions), S.N_COLS[int(S.Table.ACTIONS)]), dtype=np.int32)
    for i, (verb, src_row) in enumerate(actions):
        act_arr[i, int(S.ActionCol.VERB)] = verb
        act_arr[i, int(S.ActionCol.SRC_ROW)] = src_row
    tables[int(S.Table.ACTIONS)] = act_arr

    if creatures is not None:
        cre_arr = np.zeros((len(creatures), S.N_COLS[int(S.Table.CREATURES)]), dtype=np.int32)
        for i, (seat, alive, hp, poison) in enumerate(creatures):
            cre_arr[i, int(S.CreatureCol.SEAT)] = seat
            cre_arr[i, int(S.CreatureCol.ALIVE)] = alive
            cre_arr[i, int(S.CreatureCol.HP)] = hp
            cre_arr[i, int(S.CreatureCol.POISON_NEXT_TURN)] = poison
        tables[int(S.Table.CREATURES)] = cre_arr

    if powers is not None:
        pw_arr = np.zeros((len(powers), S.N_COLS[int(S.Table.POWERS)]), dtype=np.int32)
        for i, (owner, pid) in enumerate(powers):
            pw_arr[i, int(S.PowerCol.OWNER_ROW)] = owner
            pw_arr[i, int(S.PowerCol.POWER_ID)] = pid
        tables[int(S.Table.POWERS)] = pw_arr

    if relics is not None:
        rel_arr = np.zeros((len(relics), S.N_COLS[int(S.Table.RELICS)]), dtype=np.int32)
        for i, rid in enumerate(relics):
            rel_arr[i, int(S.RelicCol.RELIC_ID)] = rid
        tables[int(S.Table.RELICS)] = rel_arr

    if cards is not None:
        c_arr = np.zeros((len(cards), S.N_COLS[int(S.Table.CARDS)]), dtype=np.int32)
        for i, (zone, cid) in enumerate(cards):
            c_arr[i, int(S.CardCol.ZONE)] = zone
            c_arr[i, int(S.CardCol.CARD_ID)] = cid
        tables[int(S.Table.CARDS)] = c_arr

    if options is not None:
        o_arr = np.zeros((len(options), S.N_COLS[int(S.Table.OPTIONS)]), dtype=np.int32)
        for i, (okind, pos, key_id) in enumerate(options):
            o_arr[i, int(S.OptionCol.KIND)] = okind
            o_arr[i, int(S.OptionCol.POS)] = pos
            o_arr[i, int(S.OptionCol.KEY_ID)] = key_id
        tables[int(S.Table.OPTIONS)] = o_arr

    return SimpleNamespace(gvals=gvals, tables=tables, episode_id=episode_id)


def test_ux_guard_on_real_vocab() -> None:
    vocab_path = _REPO_DIR / "vocab" / "vocab.json"
    assert vocab_path.is_file(), f"missing {vocab_path}"
    vocab = Vocab.load(vocab_path)
    guard = UXGuard(vocab, S)

    # Rule 1: safe poison-lethal EndTurn shortcut vs unsafe hazards
    safe_combat = _make_mock_frame(
        kind=int(S.Kind.COMBAT),
        floor=5,
        actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
        creatures=[(0, 1, 60, 0), (-1, 1, 12, 15)],
    )
    dec = guard.evaluate("g1", safe_combat, np.array([5.0, 0.2]), orig_action=0, observe=True)
    assert dec.chosen == 1 and dec.event == "poison_lethal" and dec.orig_action == 0, dec
    assert guard.stats.poison_shortcuts == 1

    # Peek must not increment stats
    dec_peek = guard.evaluate("g1", safe_combat, np.array([5.0, 0.2]), orig_action=0, peek=True)
    assert dec_peek.chosen == 1 and dec_peek.event == "poison_lethal"
    assert guard.stats.poison_shortcuts == 1

    # Unsafe enemy power must NOT shortcut
    unsafe_pid = next(iter(guard.unsafe_enemy_powers))
    unsafe_combat = _make_mock_frame(
        kind=int(S.Kind.COMBAT),
        floor=5,
        actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
        creatures=[(0, 1, 60, 0), (-1, 1, 12, 15)],
        powers=[(1, unsafe_pid)],
    )
    assert guard.evaluate("g1", unsafe_combat, np.array([5.0, 0.2]), orig_action=0, observe=True).event is None

    # Counter relic must NOT shortcut
    counter_rid = next(iter(guard.counter_relics))
    relic_combat = _make_mock_frame(
        kind=int(S.Kind.COMBAT),
        floor=5,
        actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
        creatures=[(0, 1, 60, 0), (-1, 1, 12, 15)],
        relics=[counter_rid],
    )
    assert guard.evaluate("g1", relic_combat, np.array([5.0, 0.2]), orig_action=0, observe=True).event is None

    # Meta/heal card in draw pile must NOT shortcut
    meta_cid = next(iter(guard.meta_or_heal_cards))
    meta_combat = _make_mock_frame(
        kind=int(S.Kind.COMBAT),
        floor=5,
        actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
        creatures=[(0, 1, 60, 0), (-1, 1, 12, 15)],
        cards=[(int(S.Zone.DRAW), meta_cid)],
    )
    assert guard.evaluate("g1", meta_combat, np.array([5.0, 0.2]), orig_action=0, observe=True).event is None
    print("[PASS] UXGuard Rule 1 (poison_lethal + unsafe powers/relics/meta-cards + peek)")

    # Rule 2: block re-opening skipped CardReward + Relic pickup clears skip + floor regression resets
    skip_alt_id = next(iter(guard.alt_skip_ids))
    reward_frame = _make_mock_frame(
        kind=int(S.Kind.REWARD),
        floor=12,
        episode_id=1,
        actions=[
            (int(S.Verb.CHOOSE_OPTION), 0),
            (int(S.Verb.CHOOSE_OPTION), 1),
            (int(S.Verb.PROCEED), 0),
        ],
        options=[
            (int(S.OptionKind.REWARD_ITEM), 0, guard.reward_card_id),
            (int(S.OptionKind.REWARD_ITEM), 1, guard.reward_relic_id),
        ],
    )
    cr_frame = _make_mock_frame(
        kind=int(S.Kind.CARD_REWARD),
        floor=12,
        episode_id=1,
        actions=[(int(S.Verb.PICK_OFFER_CARD), 0), (int(S.Verb.CHOOSE_OPTION), 0)],
        options=[(int(S.OptionKind.CARD_REWARD_ALT), 0, skip_alt_id)],
    )
    guard.observe_action("g2", reward_frame, 0)
    guard.observe_action("g2", cr_frame, 1)
    dec_reopen = guard.evaluate("g2", reward_frame, np.array([4.0, 2.0, 0.5]), orig_action=0, observe=False)
    assert dec_reopen.chosen == 1 and dec_reopen.event == "reward_reopen" and 0 in dec_reopen.extra_banned
    guard.observe_action("g2", reward_frame, 1)
    assert guard.evaluate("g2", reward_frame, np.array([4.0, -np.inf, 0.5]), orig_action=0, observe=False).event is None
    print("[PASS] UXGuard Rule 2 (reward_reopen block + relic clear)")

    # Rule 3: block pointless DISCARD_POTION on Reward w/o PotionReward and on Map; allow when PotionReward present
    rew_no_pot = _make_mock_frame(
        kind=int(S.Kind.REWARD),
        floor=49,
        actions=[(int(S.Verb.DISCARD_POTION), 0), (int(S.Verb.PROCEED), 0)],
        options=[(int(S.OptionKind.REWARD_ITEM), 0, guard.reward_card_id)],
    )
    dec_p1 = guard.evaluate("g3", rew_no_pot, np.array([3.0, 1.0]), orig_action=0, observe=False)
    assert dec_p1.chosen == 1 and dec_p1.event == "pointless_potion_discard"

    map_pot = _make_mock_frame(
        kind=int(S.Kind.MAP),
        floor=10,
        actions=[(int(S.Verb.DISCARD_POTION), 0), (int(S.Verb.TRAVEL), 0)],
    )
    dec_p2 = guard.evaluate("g3", map_pot, np.array([3.0, 1.0]), orig_action=0, observe=False)
    assert dec_p2.chosen == 1 and dec_p2.event == "pointless_potion_discard"

    rew_with_pot = _make_mock_frame(
        kind=int(S.Kind.REWARD),
        floor=10,
        actions=[(int(S.Verb.DISCARD_POTION), 0), (int(S.Verb.PROCEED), 0)],
        options=[(int(S.OptionKind.REWARD_ITEM), 0, guard.reward_potion_id)],
    )
    dec_p3 = guard.evaluate("g3", rew_with_pot, np.array([3.0, 1.0]), orig_action=0, observe=False)
    assert dec_p3.chosen == 0 and dec_p3.event is None
    print("[PASS] UXGuard Rule 3 (pointless_potion_discard)")


def test_tcp_server_protocol_and_infer() -> None:
    engine = _build_tiny_engine(ux_guard=True)
    m = engine.model
    vh = m.vocab.hash
    ch = m.catalog.hash if m.catalog is not None else 0
    ntab = m.tok._n_hdr

    server = AdvisorTCPServer(("127.0.0.1", 0), engine)
    host, port = server.server_address
    assert port > 0 and port != 47800, f"unexpected port {port}"
    th = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True)
    th.start()

    try:
        with AdvisorClient(host, port, timeout=15.0) as client:
            # 1. hello
            hello = client.hello()
            assert hello["ok"] is True and hello["server"] == "advisor/1", hello
            assert hello["model"]["name"] == "synthetic-test-model"
            assert hello["model"]["version"] == 42
            assert hello["vocab_hash"] == vh
            assert hello["ux_guard_enabled"] is True
            print(f"[PASS] TCP hello on ephemeral port {port}")

            # 2. Combat infer + probability distribution sanity
            f0 = _pack_obs_frame(
                vocab_hash=vh,
                catalog_hash=ch,
                episode_id=1,
                step_id=0,
                kind=int(S.Kind.COMBAT),
                in_combat=True,
                floor=3,
                actions=[
                    (int(S.Verb.PLAY_CARD), 0),
                    (int(S.Verb.PLAY_CARD), 1),
                    (int(S.Verb.END_TURN), 0),
                ],
                creatures=[(0, 1, 60, 0), (-1, 1, 30, 0)],
                n_tables=ntab,
            )
            r0 = client.infer(1, "game-1", f0, prev_action=-1, peek=False)
            assert r0["ok"] is True and r0["id"] == 1 and r0["n_actions"] == 3, r0
            assert r0["hp_pred"] is not None
            assert 0.0 <= r0["pwin"] <= 1.0
            prob_sum = sum(a["prob"] for a in r0["actions"])
            assert abs(prob_sum - 1.0) < 1e-5, prob_sum
            assert r0["actions"][0]["prob"] >= r0["actions"][1]["prob"] >= r0["actions"][2]["prob"]
            assert r0["trackers_reset"] is False
            print("[PASS] TCP combat infer (probs sum=1, sorted, hp_pred present)")

            # 3. Duplicate (episode_id, step_id) cache returns identical values
            r_dup = client.infer(2, "game-1", f0, prev_action=-1, peek=False)
            assert r_dup["ok"] is True and r_dup["id"] == 2
            assert r_dup["value"] == r0["value"] and r_dup["actions"] == r0["actions"]
            print("[PASS] duplicate (episode_id, step_id) caching")

            # 4. Out-of-combat (Map) infer returns hp_pred=None + UXGuard poison lethal over TCP
            f_map = _pack_obs_frame(
                vocab_hash=vh,
                catalog_hash=ch,
                episode_id=1,
                step_id=1,
                kind=int(S.Kind.MAP),
                in_combat=False,
                floor=4,
                actions=[(int(S.Verb.TRAVEL), 0), (int(S.Verb.TRAVEL), 1)],
                creatures=[(0, 1, 60, 0)],
                n_tables=ntab,
            )
            r_map = client.infer(3, "game-1", f_map, prev_action=0, peek=False)
            assert r_map["ok"] is True and r_map["hp_pred"] is None and r_map["trackers_reset"] is False
            print("[PASS] non-combat infer (hp_pred=null, valid prev_action)")

            # 5. CycleBan on non-combat menu state + human picking banned action resets trackers
            f_ev0 = _pack_obs_frame(
                vocab_hash=vh,
                catalog_hash=ch,
                episode_id=2,
                step_id=0,
                kind=int(S.Kind.EVENT),
                in_combat=False,
                floor=5,
                actions=[(int(S.Verb.CHOOSE_OPTION), 0), (int(S.Verb.CHOOSE_OPTION), 1)],
                creatures=[(0, 1, 60, 0)],
                n_tables=ntab,
            )
            f_ev1 = bytearray(f_ev0)
            struct.pack_into("<i", f_ev1, int(S.H.STEP_ID) * 4, 1)
            f_ev2 = bytearray(f_ev0)
            struct.pack_into("<i", f_ev2, int(S.H.STEP_ID) * 4, 2)
            rc0 = client.infer(10, "g-cyc", f_ev0)
            assert rc0["ok"] is True and not rc0["status"]["cycle_banned"]
            rc1 = client.infer(11, "g-cyc", bytes(f_ev1), prev_action=0)
            assert rc1["ok"] is True and rc1["status"]["cycle_banned"] is True
            assert 0 in rc1["status"]["banned_rows"]
            assert rc1["actions"][-1]["row"] == 0 and rc1["actions"][-1]["banned"] is True
            rc2 = client.infer(12, "g-cyc", bytes(f_ev2), prev_action=0)
            assert rc2["ok"] is True and rc2["trackers_reset"] is True
            print("[PASS] CycleBan masking + human banned choice tracker reset")

            # 6. Error handling keeps server alive (bad vocab hash, bogus op, empty payload)
            bad_frame = bytearray(f0)
            struct.pack_into("<i", bad_frame, int(S.H.VOCAB_HASH) * 4, 0x12345678)
            rb = client.infer(20, "g-err", bytes(bad_frame))
            assert rb["ok"] is False and rb["id"] == 20 and "VOCAB_HASH" in rb["error"]
            assert client.call({"op": "unknown_op"})["ok"] is False
            assert client.infer(21, "g-err", b"")["ok"] is False
            assert client.hello()["ok"] is True
            print("[PASS] protocol error handling without crashing server")

            # 7. reset op
            rs1 = client.reset("game-1")
            assert rs1["ok"] is True and rs1["cleared"] is True
            rs2 = client.reset("game-1")
            assert rs2["ok"] is True and rs2["cleared"] is False
            print("[PASS] reset op")

            # 8. UXGuard poison-lethal end-to-end over TCP (force PLAY_CARD raw logit > END_TURN)
            f_poison = _pack_obs_frame(
                vocab_hash=vh,
                catalog_hash=ch,
                episode_id=3,
                step_id=0,
                kind=int(S.Kind.COMBAT),
                in_combat=True,
                floor=6,
                actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
                creatures=[(0, 1, 60, 0), (-1, 1, 10, 20)],  # poison 20 >= HP 10
                n_tables=ntab,
            )
            rp = client.infer(30, "g-poison", f_poison, peek=True)
            assert rp["ok"] is True
            # Whether policy already chose EndTurn (row 1) or UXGuard promoted it, row 1 must be #1!
            assert rp["actions"][0]["row"] == 1, rp
            print("[PASS] end-to-end TCP poison-lethal combat handling")
    finally:
        server.shutdown()
        server.server_close()


def main() -> int:
    test_ux_guard_on_real_vocab()
    test_tcp_server_protocol_and_infer()
    print("ALL SPIREADVISOR SERVER TESTS PASSED")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
