using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rewards;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;

namespace SpireAdvisor.Ui;

/// <summary>A game UI node that belongs to an action, and what part of the action it is.</summary>
public struct UiTarget
{
    public Control Node;

    /// <summary>0 = what you click (card, button, map node), 1 = the target of a card / potion.</summary>
    public int Role;
}

/// <summary>
/// Finds the game's own UI nodes for a legal action (read only: nodes are looked up, never changed). The same lookups the
/// assist uses to click; here they only tell the highlighter where to draw.
/// </summary>
public static class UiLocator
{
    public static void Find(DecisionKind kind, LegalAction a, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? selection, List<UiTarget> into)
    {
        into.Clear();
        IOverlayScreen? top = NOverlayStack.Instance?.Peek();
        Node? topNode = top as Node;
        bool topValid = topNode != null && GodotObject.IsInstanceValid(topNode);
        switch (a.Verb)
        {
            case Verb.PlayCard:
                Add(into, HandHolder(a.Source.Card), 0);
                Add(into, CreatureNode(a.Target), 1);
                return;
            case Verb.UsePotion:
            case Verb.DiscardPotion:
            {
                NRun? nrun = NRun.Instance;
                IReadOnlyList<MegaCrit.Sts2.Core.Nodes.Potions.NPotionHolder>? holders =
                    nrun != null && GodotObject.IsInstanceValid(nrun) ? nrun.GlobalUi?.TopBar?.PotionContainer?.Holders : null;
                if (holders != null && a.Source.Index >= 0 && a.Source.Index < holders.Count)
                {
                    Add(into, holders[a.Source.Index], 0);
                }
                Add(into, CreatureNode(a.Target), 1);
                return;
            }
            case Verb.EndTurn:
            {
                NCombatRoom? combatRoom = NCombatRoom.Instance;
                Add(into, combatRoom != null && GodotObject.IsInstanceValid(combatRoom) ? combatRoom.Ui?.EndTurnButton : null, 0);
                return;
            }
            case Verb.Travel:
            {
                NMapScreen? map = NMapScreen.Instance;
                MapPoint mp = a.Source.MapPoint;
                Add(into, map != null && GodotObject.IsInstanceValid(map) ? Assist.FindAll<NMapPoint>(map).FirstOrDefault(p => GodotObject.IsInstanceValid(p) && p.Point == mp) : null, 0);
                return;
            }
        }
        switch (kind)
        {
            case DecisionKind.Confirm:
            {
                if (NModalContainer.Instance?.OpenModal is NAbandonRunConfirmPopup popup
                    && GodotObject.IsInstanceValid(popup)
                    && popup._verticalPopup is NVerticalPopup vp
                    && GodotObject.IsInstanceValid(vp))
                {
                    Add(into, a.Source.Index == 1 ? vp.YesButton : vp.NoButton, 0);
                }
                return;
            }
            case DecisionKind.Reward when topValid && top is NRewardsScreen rs:
                Add(into, a.Verb == Verb.Proceed ? rs._proceedButton : Assist.FindAll<NRewardButton>(rs).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && b.Reward == a.Source.Reward), 0);
                return;
            case DecisionKind.CardReward when topValid && top is NCardRewardSelectionScreen cr:
                if (a.Verb == Verb.PickOfferCard)
                {
                    Add(into, cr._cardRow != null && GodotObject.IsInstanceValid(cr._cardRow)
                        ? Assist.FindAll<NCardHolder>(cr._cardRow).FirstOrDefault(h => GodotObject.IsInstanceValid(h) && !h.IsQueuedForDeletion() && h.CardModel == a.Source.Card)?.Hitbox
                        : null, 0);
                }
                else
                {
                    int k = IndexOf(cr._extraOptions, a.Source.Object);
                    if (cr._rewardAlternativesContainer != null && GodotObject.IsInstanceValid(cr._rewardAlternativesContainer))
                    {
                        List<NCardRewardAlternativeButton> alts = Assist.FindAll<NCardRewardAlternativeButton>(cr._rewardAlternativesContainer).Where(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion()).ToList();
                        Add(into, k >= 0 && k < alts.Count ? alts[k] : null, 0);
                    }
                }
                return;
            case DecisionKind.CardSelect:
                CardSelect(a, selKind, picked, selection, topValid ? top : null, into);
                return;
            case DecisionKind.Event:
                Event(a, topValid ? top : null, into);
                return;
            case DecisionKind.Rest:
            {
                NRestSiteRoom? rest = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.RestSiteRoom : null;
                if (rest != null && GodotObject.IsInstanceValid(rest))
                {
                    Add(into, a.Verb == Verb.Proceed
                        ? rest.ProceedButton
                        : Assist.FindAll<NRestSiteButton>(rest).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && ReferenceEquals(b.Option, a.Source.RestOption)), 0);
                }
                return;
            }
            case DecisionKind.Shop:
                Shop(a, into);
                return;
            case DecisionKind.Treasure:
            {
                NTreasureRoom? t = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.TreasureRoom : null;
                if (t == null || !GodotObject.IsInstanceValid(t))
                {
                    return;
                }
                if (a.Verb == Verb.OpenChest)
                {
                    Add(into, t._chestButton, 0);
                }
                else if (a.Verb == Verb.ChooseOption)
                {
                    var holders = t._relicCollection != null && GodotObject.IsInstanceValid(t._relicCollection) ? t._relicCollection.HoldersInUse : null;
                    Add(into, holders != null && a.Source.Index >= 0 && a.Source.Index < holders.Count ? holders[a.Source.Index] : null, 0);
                }
                else
                {
                    Add(into, t.ProceedButton, 0);
                }
                return;
            }
            case DecisionKind.Bundle when topValid && top is NChooseABundleSelectionScreen bs:
                if (bs._bundlePreviewContainer != null && GodotObject.IsInstanceValid(bs._bundlePreviewContainer) && bs._bundlePreviewContainer.Visible)
                {
                    bool same = a.Verb == Verb.ChooseOption && bs._selectedBundle != null && ReferenceEquals(bs._selectedBundle.Bundle, a.Source.Object);
                    Add(into, same ? bs._previewConfirmButton : bs._previewCancelButton, 0);
                }
                else
                {
                    Add(into, a.Verb == Verb.Skip
                        ? bs._skipButton
                        : Assist.FindAll<NCardBundle>(bs).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && ReferenceEquals(b.Bundle, a.Source.Object))?.Hitbox, 0);
                }
                return;
            case DecisionKind.Crystal when topValid && top is NCrystalSphereScreen cs:
            {
                CrystalSphereCell cell = (CrystalSphereCell)a.Source.Object!;
                Add(into, Assist.FindAll<NCrystalSphereCell>(cs).FirstOrDefault(c => GodotObject.IsInstanceValid(c) && ReferenceEquals(c.Entity, cell)), 0);
                CrystalSphereMinigame.CrystalSphereToolType tool = (CrystalSphereMinigame.CrystalSphereToolType)a.Aux;
                if (cs._entity.CrystalSphereTool != tool)
                {
                    Add(into, tool == CrystalSphereMinigame.CrystalSphereToolType.Big ? cs._bigDivinationButton : cs._smallDivinationButton, 0);
                }
                return;
            }
        }
    }

    private static void CardSelect(LegalAction a, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? b, IOverlayScreen? top, List<UiTarget> into)
    {
        bool handMode = selKind is CardSelectKind.Hand or CardSelectKind.HandDiscard or CardSelectKind.HandUpgrade;
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand != null && !GodotObject.IsInstanceValid(hand))
        {
            hand = null;
        }
        switch (a.Verb)
        {
            case Verb.SelectCard:
            {
                HashSet<CardModel> instances = new HashSet<CardModel>();
                if (b != null)
                {
                    foreach (CardModel c in b.Raw)
                    {
                        if (b.OrdinalOf(c) == a.Source.Index && !picked.Contains(c))
                        {
                            instances.Add(c);
                        }
                    }
                }
                else
                {
                    instances.Add(a.Source.Card);
                }
                if (handMode)
                {
                    Add(into, hand?.ActiveHolders.FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardNode?.Model is CardModel cm && instances.Contains(cm))?.Hitbox, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindAll<NCardHolder>(screen).FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardModel != null && instances.Contains(h.CardModel) && h.IsVisibleInTree())?.Hitbox, 0);
                }
                return;
            }
            case Verb.ConfirmSelection:
                if (handMode)
                {
                    Add(into, hand?._selectModeConfirmButton, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindDeckConfirmButton(screen, preferPreview: true), 0);
                }
                return;
            case Verb.Skip:
                if (top is NChooseACardSelectionScreen choose && GodotObject.IsInstanceValid(choose))
                {
                    Add(into, choose._skipButton, 0);
                }
                else if (handMode)
                {
                    Add(into, hand?._selectModeConfirmButton, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindDeckConfirmButton(screen, preferPreview: true), 0);
                }
                return;
            case Verb.Cancel:
                if (top is Node s && GodotObject.IsInstanceValid(s))
                {
                    Assist.FindDeckCancelButtons(s, out NBackButton? previewCancel, out NBackButton? closeBtn);
                    Control? target = Assist.Clickable(previewCancel)
                        ? previewCancel
                        : Assist.Clickable(closeBtn)
                            ? closeBtn
                            : Assist.FindAll<NBackButton>(s).FirstOrDefault(Assist.Clickable);
                    Add(into, target, 0);
                }
                return;
        }
    }

    private static void Event(LegalAction a, IOverlayScreen? top, List<UiTarget> into)
    {
        if (a.Verb == Verb.Proceed && top is NCrystalSphereScreen crystal && GodotObject.IsInstanceValid(crystal))
        {
            Add(into, crystal._proceedButton, 0);
            return;
        }
        NEventRoom? ev = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.EventRoom : null;
        if (ev == null || !GodotObject.IsInstanceValid(ev) || ev.Layout == null || !GodotObject.IsInstanceValid(ev.Layout))
        {
            return;
        }
        if (ev.Layout is NAncientEventLayout anc && GodotObject.IsInstanceValid(anc)
            && anc._dialogueHitbox is Control hit && GodotObject.IsInstanceValid(hit)
            && hit.Visible && (hit is not MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl cc || cc.IsEnabled))
        {
            Add(into, hit, 0);
            return;
        }
        List<NEventOptionButton> buttons = ev.Layout.OptionButtons.Where(b => GodotObject.IsInstanceValid(b) && b.Option != null && !b.IsQueuedForDeletion()).ToList();
        Add(into, a.Verb == Verb.Proceed ? buttons.FirstOrDefault(b => b.IsVisibleInTree()) : buttons.FirstOrDefault(b => ReferenceEquals(b.Option, a.Source.EventOption)), 0);
    }

    private static void Shop(LegalAction a, List<UiTarget> into)
    {
        NRun? nrun = NRun.Instance;
        if (nrun == null || !GodotObject.IsInstanceValid(nrun))
        {
            return;
        }
        NMerchantRoom? room = nrun.MerchantRoom;
        if (room != null && !GodotObject.IsInstanceValid(room))
        {
            room = null;
        }
        NFakeMerchant? fake = nrun.EventRoom != null && GodotObject.IsInstanceValid(nrun.EventRoom) ? nrun.EventRoom.CustomEventNode as NFakeMerchant : null;
        if (fake != null && !GodotObject.IsInstanceValid(fake))
        {
            fake = null;
        }
        NMerchantInventory? inv = room != null ? room.Inventory : fake?.Inventory;
        if (inv != null && !GodotObject.IsInstanceValid(inv))
        {
            inv = null;
        }
        if (a.Verb == Verb.Proceed)
        {
            // leaving with the inventory open starts with its close button; the proceed button is marked once it is closed
            Add(into, inv != null && inv.IsOpen ? inv._backButton : room != null ? room.ProceedButton : fake?._proceedButton, 0);
            return;
        }
        if (inv != null && inv.IsOpen)
        {
            // the slot's click area: the slot root's own rect does not match the card / relic / potion drawn in it
            Add(into, Assist.FindAll<NMerchantSlot>(inv).FirstOrDefault(s => GodotObject.IsInstanceValid(s) && ReferenceEquals(s.Entry, a.Source.Object))?.Hitbox, 0);
            return;
        }
        // the inventory is closed: the merchant opens it
        Add(into, room != null ? room.MerchantButton : fake?.MerchantButton, 0);
    }

    private static Control? HandHolder(CardModel card)
    {
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand == null || !GodotObject.IsInstanceValid(hand))
        {
            return null;
        }
        return hand.ActiveHolders.FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardNode != null && h.CardNode.Model == card)?.Hitbox;
    }

    private static Control? CreatureNode(GameRef target)
    {
        if (target.IsNone)
        {
            return null;
        }
        NCombatRoom? combat = NCombatRoom.Instance;
        if (combat == null || !GodotObject.IsInstanceValid(combat))
        {
            return null;
        }
        return combat.GetCreatureNode(target.Creature)?.Hitbox;
    }

    private static int IndexOf<T>(IReadOnlyList<T> list, object? o)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], o))
            {
                return i;
            }
        }
        return -1;
    }

    private static void Add(List<UiTarget> into, Control? node, int role)
    {
        if (node != null && GodotObject.IsInstanceValid(node))
        {
            into.Add(new UiTarget { Node = node, Role = role });
        }
    }
}
/// <summary>
/// Recommendation marks used to be drawn on the game UI. The external window lists them instead, so this type only keeps the call shape.
/// </summary>
public sealed class Highlighter
{
    public bool Enabled = true;

    public Highlighter(Node parent, float scale)
    {
        _ = parent;
        _ = scale;
    }

    public (bool resolved, bool visible, string nodes) TopStatus() => (false, false, "");

    public void Clear()
    {
    }

    public void Set(DecisionKind kind, IReadOnlyList<LegalAction> actions, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? selection,
        IReadOnlyList<(int row, double prob)> ranked, bool auto)
    {
        _ = kind;
        _ = actions;
        _ = selKind;
        _ = picked;
        _ = selection;
        _ = ranked;
        _ = auto;
    }

    public void Update(double delta)
    {
        _ = delta;
    }
}
