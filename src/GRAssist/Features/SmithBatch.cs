using System;

namespace GRAssist;

/// <summary>One craftsman order in flight, confirmed only by a higher grade on the same item.
/// All times are unscaled milliseconds. A craftsman panel freezes the world.</summary>
internal sealed class SmithBatch
{
    internal enum Decision { Wait, Order, Stop }
    internal readonly record struct Target(int Epoch, long Panel, bool Main, int ItemId, long ItemPtr);
    internal readonly record struct Offer(int Grade, int Copper, int Cost, int Left, string Blocked);

    private const int ConfirmMs = 3000, SettleMs = 125, LastRebateMs = 650;
    private long _orderedAt, _changedAt;
    private bool _waiting;
    private Offer _last;
    internal bool Active { get; private set; }
    internal Target Weapon { get; private set; }
    internal int StartGrade { get; private set; }
    internal int Grade { get; private set; }
    internal int Orders { get; private set; }
    internal string Reason { get; private set; }

    internal void Start(Target weapon, int grade, long now)
    {
        Weapon = weapon;
        Grade = StartGrade = grade;
        Orders = 1; // the player's own accepted click
        Active = _waiting = true;
        _orderedAt = now;
        Reason = null;
    }

    internal Decision Stop(string reason)
    {
        Active = _waiting = false;
        Reason = reason;
        return Decision.Stop;
    }

    internal Decision Poll(Target weapon, Offer offer, long now)
    {
        if (!Active) return Decision.Stop;
        if (weapon != Weapon || weapon.ItemId <= 0 || weapon.ItemPtr == 0) return Stop("weapon-changed");
        if (offer.Grade < Grade) return Stop("grade-changed");
        if (_waiting && offer.Grade == Grade)
            return now - _orderedAt >= ConfirmMs ? Stop("no-confirmation") : Decision.Wait;

        // Actual grade, not money spent or a predicted +1. The game may waive a charge,
        // grant several levels at once, change the price, or post a rebate afterwards.
        if (offer.Grade > Grade)
        {
            Grade = offer.Grade;
            _waiting = false;
            _last = offer;
            _changedAt = now;
            return Decision.Wait;
        }
        if (now - _orderedAt >= ConfirmMs) return Stop("unstable-offer");
        if (offer != _last) { _last = offer; _changedAt = now; }
        string why = offer.Blocked;
        if (offer.Left <= 0) why = "no-uses";
        else if (offer.Cost < 0) why ??= "invalid-price";
        else if (offer.Copper < 0) why = "unknown-balance";
        else if (offer.Copper < offer.Cost) why = "insufficient";
        if (now - _changedAt < (why == null ? SettleMs : LastRebateMs)) return Decision.Wait;
        if (why != null) return Stop(why);
        _orderedAt = now;
        _waiting = true;
        Orders++;
        return Decision.Order;
    }
}
