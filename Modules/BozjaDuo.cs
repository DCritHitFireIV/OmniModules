#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Linq;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
#if !BOZJA_CHECKS
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.DutyState;
using Dalamud.Plugin.Services;
using InfoProxyCrossRealm = FFXIVClientStructs.FFXIV.Client.UI.Info.InfoProxyCrossRealm;
using OmenTools;
using OmenTools.Dalamud.Services.Game.Object.Abstractions.ObjectKinds;
using OmenTools.Extensions;
using OmenTools.OmenService;
using OmniToolbox.Common.Module.Abstractions;
using OmniToolbox.Common.Module.Enums;
using OmniToolbox.Common.Module.Models;
using OmniToolbox.Host;
using OmniToolbox.UI;
using OmniToolbox.UI.Controls;
using TreeTools.Lifecycle;
using BzQueue = OmniToolbox.Game.DutyQueueHelper;
using BzQueueState = FFXIVClientStructs.FFXIV.Client.Enums.ContentsFinderQueueState;
using BzFinder = FFXIVClientStructs.FFXIV.Client.Game.UI.ContentsFinder;
using BzDrop = FFXIVClientStructs.FFXIV.Client.Game.UI.Loot;
using BzRoll = FFXIVClientStructs.FFXIV.Client.Game.UI.RollState;
using BzResult = FFXIVClientStructs.FFXIV.Client.Game.UI.RollResult;
using BzMode = FFXIVClientStructs.FFXIV.Client.Game.UI.LootMode;
using BzWindow = FFXIVClientStructs.FFXIV.Client.UI.AddonNeedGreed;
using BzGui = FFXIVClientStructs.FFXIV.Component.GUI;
using BzAddon = OmenTools.Interop.Game.Helpers.AddonHelper;
using BzExit = OmenTools.Interop.Game.ExecuteCommand.Implementations.DutyCommand;
using BzGame = FFXIVClientStructs.FFXIV.Client.Game;
using BzInv = FFXIVClientStructs.FFXIV.Client.Game.InventoryType;
using BzSets = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureGearsetModule;
using BzContext = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInventoryContext;
using Nav = TreeTools.Dalamud.NavexNavigation;
using NavexIPC = OmenTools.Dalamud.NavexIPC;
#endif

namespace OmniToolbox.TreeHouseOnline;

#if BOZJA_CHECKS
internal sealed class BozjaDuo
#else
[ModuleApiVersion(1)]
public sealed class BozjaDuo : OmniModuleBase
#endif
{
    internal const uint Territory = 913;
    internal static bool? ReadAiIndicator(string? display)
    {
        string raw=(display??"").Trim().Replace('：',':');
        if (!raw.StartsWith("AI:", StringComparison.OrdinalIgnoreCase)) return null;
        return raw[3..].Trim().ToLowerInvariant() switch
        {
            "on" or "开" or "开启" or "已开启" or "已启用"=>true,
            "off" or "关" or "关闭" or "已关闭" or "已停用"=>false,
            _=>null
        };
    }
    // Flag 84 is also set in a normal cross-world party. The roster rejects alliances.
    internal static bool IdleForInventory(bool normal, bool flagged, bool allowedOnly, bool verifiedCrossParty) =>
        normal && allowedOnly && (!flagged || verifiedCrossParty);
    internal static readonly Vector3 Center = new(35, -24, -683);
    // Knockback can leave a live actor just beyond the 20y wall. This is a
    // source-only exception. It must never expand the set of valid waypoints.
    internal static bool JustBeyondFence(Vector2 here)
    {
        float edge=MathF.Max(MathF.Abs(here.X-Center.X),MathF.Abs(here.Y-Center.Z));
        return edge is >20f and <=21f;
    }
    internal enum Role { None, Damage, Catch }
    internal enum Phase
    {
        Idle, Opening, Walking, Targeting, Waiting, Confirming,
        Selected, Confirmed, Unconfirmed, Stopped, Timeout, NavBusy, RouteLost, Failed
    }

    // Canonical IDs permit exact cross-client comparison without allocating arrays per frame.
    internal readonly record struct PartyIds(ulong A, ulong B, ulong C, ulong D,
        ulong E, ulong F, ulong G, ulong H);

    internal readonly record struct Roster(uint Zone, ulong Self, int Count, ulong First, ulong Second,
        ulong Third = 0, ulong Fourth = 0, ulong Fifth = 0, ulong Sixth = 0,
        ulong Seventh = 0, ulong Eighth = 0, ulong Leader = 0)
    {
        internal ulong this[int i] => i >= Count ? 0 : i switch
        {
            0 => First, 1 => Second, 2 => Third, 3 => Fourth,
            4 => Fifth, 5 => Sixth, 6 => Seventh, 7 => Eighth, _ => 0
        };

        internal bool Contains(ulong id)
        {
            if (id == 0 || Count is < 2 or > 8) return false;
            for (var i = 0; i < Count; i++)
                if (this[i] == id) return true;
            return false;
        }

        internal bool Valid
        {
            get
            {
                if (!Contains(Self)) return false;
                for (var i = 0; i < Count; i++)
                {
                    var id = this[i];
                    if (id == 0) return false;
                    for (var j = 0; j < i; j++)
                        if (id == this[j]) return false;
                }
                return true;
            }
        }

        internal bool IsLeader => Self == Leader && Valid;

        internal bool HasLeader => Contains(Leader) && Valid;

        internal static Roster FromIds(uint zone, ulong self, ReadOnlySpan<ulong> ids,
            int leaderIndex, bool localLeader)
        {
            int count = ids.Length;
            if (count is < 2 or > 8) return new(zone, self, count, 0, 0);
            Span<ulong> slots = stackalloc ulong[8];
            slots.Clear();
            ids.CopyTo(slots);
            var party = new Roster(zone, self, count, slots[0], slots[1], slots[2], slots[3],
                slots[4], slots[5], slots[6], slots[7]);
            ulong leader = party[leaderIndex];
            return leader != 0 && (leader == self) == localLeader && party.Valid
                ? party with { Leader = leader } : party;
        }

        internal PartyIds Members
        {
            get
            {
                if (Count is < 2 or > 8) return default;
                Span<ulong> ids = stackalloc ulong[8]
                    { this[0], this[1], this[2], this[3], this[4], this[5], this[6], this[7] };
                ids[..Count].Sort();
                return new(ids[0], ids[1], ids[2], ids[3], ids[4], ids[5], ids[6], ids[7]);
            }
        }

        internal bool SameParty(Roster other) => Self == other.Self && Count == other.Count
            && Valid && other.Valid && Members == other.Members;
    }

    internal readonly record struct Frame(Roster Party, Vector3 Position, bool Alive,
        bool Ready, bool Combat, bool Clash);

    internal static bool Boss(uint data, uint name, bool targetable, bool alive) =>
        data == 11589 && name == 9341 && targetable && alive;

    internal static bool Contact(uint data, bool targetable, bool reachable) =>
        data is 2011052 or 2011055 && targetable && reachable;

    // All calls are synchronous. No object reference or callback survives a frame.
    internal interface IGame
    {
        bool CanWalk { get; }
        bool InsideArena(Vector2 p, float inset = 1.5f) => false;
        bool PendingRoute => false;
        void Walk(Vector3 point);
        IReadOnlyList<Vector3>? CurrentPath { get; }
        void Stop();
        bool? SelectBoss();
        Vector3? ContactPoint => null;
        Action? FindContact();
    }

    internal sealed class Round(IGame game)
    {
        private enum Admission { New, Closed, Wiped }
        private Admission admission;
        private Role role;
        private Roster admitted;
        private long nextContactScan, retryAt, approachRetryAt;
        private Vector3? approach, clicked;
        private Vector3 clickedFrom, approachRetryFrom;
        private bool retrySpent, approachRetried;
        private Phase? fallen;
        private long deadline;
        private volatile bool cancelRequested;
        private Vector3? owned;
        private Vector3? prefix;
        private long letPathFinish;
        private string routeRead = "none";
        private const float ArrivalSquared = .35f * .35f;
        private bool steeringBusy, steeringCancelled, updating, contactPending;
        internal bool ContactBusy => State==Phase.Confirming ||
            State==Phase.Waiting && (approach.HasValue || contactPending);
        internal bool Steering => Destination.HasValue;
        internal Vector2? Destination { get; private set; }

        private static Vector3 Mark(Vector3 point)
        {
            // Ground movement ignores Y. Tag each route with 1..8192 float steps.
            point.Y = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(point.Y)
                + 1 + (Interlocked.Increment(ref serial) & 8191));
            return point;
        }

        private bool DropDodge()
        {
            if (!Steering) return true;
            Destination = null;
            return Release(true);
        }

        private bool CanSteerFrom(Vector3 here,Vector2 dest)
        {
            var source=new Vector2(here.X,here.Z);
            return game.InsideArena(source,0) ||
                JustBeyondFence(source) && MathF.Abs(here.Y-Center.Y)<=2f &&
                dest==new Vector2(Center.X,Center.Z);
        }

        // Only this claim may be changed here. Contact and opening routes use the same
        // provider and must survive a null goal or an interrupted planner callback.
        internal bool Steer(long now, Vector3 here, Vector2? goal)
        {
            if (steeringBusy || (updating && goal != null)) return false;
            if (!Steering && goal == null) return true;
            if (steeringCancelled || State is not (Phase.Selected or Phase.Waiting or Phase.Confirmed) ||
                approach.HasValue || (!Steering && owned.HasValue)) return false;
            var phase = State;
            steeringBusy = true;
            bool ok = false;
            try
            {
                if (goal is not { } dest) ok = DropDodge();
                else if (!cancelRequested && !contactPending &&
                    (phase != Phase.Waiting || now < deadline) &&
                    float.IsFinite(here.X) && float.IsFinite(here.Y) && float.IsFinite(here.Z) &&
                    float.IsFinite(dest.X) && float.IsFinite(dest.Y) &&
                    CanSteerFrom(here,dest) && game.InsideArena(dest,3f) && CanContinue(phase))
                {
                    if (Vector2.DistanceSquared(new(here.X, here.Z), dest) <= ArrivalSquared)
                        ok = DropDodge();
                    else if (Destination == dest && owned is { } current)
                    {
                        if (game.PendingRoute) owned = null;
                        else ok = CheckPath(current);
                    }
                    else if (DropDodge() && CanContinue(phase) &&
                        (phase != Phase.Waiting || game.ContactPoint == null) && CanContinue(phase) &&
                        game.CanWalk && CanContinue(phase))
                    {
                        var mark = Mark(new(dest.X, Center.Y, dest.Y));
                        prefix = here;
                        Destination = dest;
                        try { game.Walk(mark); }
                        finally { ok = CheckPath(mark); }
                    }
                }
            }
            catch { ok = false; }
            finally
            {
                // A synchronous Cancel/Wipe can precede the first ownership read.
                // Finish defers cleanup here so no nested callback starts or stops twice.
                if (!ok || State != phase || cancelRequested)
                {
                    Destination = null;
                    bool released = Release(true);
                    if (cancelRequested) Cancel();
                    if (!released && State != phase) State = Phase.RouteLost;
                    ok = false;
                }
                steeringBusy = false;
            }
            return ok;
        }

        private void RouteTrace(string kind, Frame frame)
        {
#if BOZJA_CHECKS
#else
            try
            {
                Vector3 p=frame.Position;
                float dx=p.X-Center.X,dz=p.Z-Center.Z;
                DebugOutput.Info($"[BozjaDuo {Revision}] center={kind} role={role} " +
                    $"xz=({p.X:F3},{p.Z:F3}) distance={MathF.Sqrt(dx*dx+dz*dz):F3} " +
                    $"combat={frame.Combat} read={routeRead} owned={owned.HasValue}");
            }
            catch (Exception) { }
#endif
        }
        private static int serial = Random.Shared.Next(8192);
        internal Phase State { get; private set; }
        internal bool Active => Steering || steeringBusy || State is Phase.Opening or Phase.Walking or Phase.Targeting
            or Phase.Waiting or Phase.Confirming;

        internal void Open(uint zone, bool restart, Role selected, long now, Roster initial, bool combat)
        {
            if (zone != Territory || admission == Admission.Closed ||
                (admission == Admission.Wiped && !restart)) return;
            admission = Admission.Closed;
            cancelRequested = false;
            role = selected;
            admitted = initial;
            // Admission is tied to the real duty start and local identity.
            // Another player's pull does not cancel this player's trip to center.
            if (!steeringBusy) prefix = null;
            letPathFinish = 0;
            fallen=null;
            approachRetryAt=0;
            approach=clicked=null;
            contactPending=steeringCancelled=false;
            retrySpent=approachRetried=false;
            routeRead = "none";
            State = initial.Zone == Territory && initial.Count is >= 0 and <= 8 &&
                role is Role.Damage or Role.Catch ? Phase.Opening : Phase.Stopped;
            deadline = now + 8_000;
        }

        internal void Wipe()
        {
            Cancel();
            admission = Admission.Wiped;
        }

        internal void Leave()
        {
            Cancel();
            admission = Admission.New;
            if (State != Phase.RouteLost) State = Phase.Idle;
        }

        internal bool RequestCancel()
        {
            if (!Active) return false;
            cancelRequested = true;
            return true;
        }

        internal void Cancel()
        {
            fallen=null;
            cancelRequested = false;
            steeringCancelled = true;
            if (Active) Finish(State == Phase.Confirming ? Phase.Unconfirmed : Phase.Stopped);
        }

        // A failed release at death forfeits the old claim permanently. A live
        // same-attempt raise may wait for verified idle, never replay Stop.
        internal bool ResolveRouteAfterDeath(bool clash)
        {
            if(State!=Phase.RouteLost || fallen==null)return true;
            if(role==Role.Catch && clash)fallen=Phase.Confirmed;
            try
            {
                if(!game.CanWalk || game.CurrentPath is not { Count:0 } || game.PendingRoute)return false;
            }
            catch { return false; }
            // Provider reads may synchronously cancel, wipe or end the session.
            if(State!=Phase.RouteLost || fallen==null || admission!=Admission.Closed ||
               cancelRequested || owned!=null || steeringBusy)return false;
            State=Phase.Stopped;
            return true;
        }

        // Called only after the session and local combat controller confirmed a
        // raise in this same attempt. Never reopen admission or replay a click.
        internal void ResumeAfterDeath(long now,bool clash=false)
        {
            if(fallen is not { } next || cancelRequested || admission!=Admission.Closed ||
                State is not (Phase.Stopped or Phase.Unconfirmed) || owned!=null || steeringBusy)return;
            fallen=null;
            steeringCancelled=contactPending=false;
            approach=clicked=prefix=null;
            approachRetryAt=0;
            approachRetried=false;
            nextContactScan=now;
            State=role==Role.Catch && clash ? Phase.Confirmed : next;
        }

        internal void Fail() => Finish(State == Phase.Confirming ? Phase.Unconfirmed : Phase.Failed);

        // Clear the claim before every read, including the final read just before Stop.
        // An unreadable or replaced path must never be reacquired.
        private bool CheckPath(Vector3 mark, bool atCenter = false)
        {
            bool canFinish = atCenter && owned == mark;
            owned = null;
            var path = game.CurrentPath;
            // The CN provider can prepend the exact local start. Once removed,
            // that prefix is never accepted again. Never claim an arbitrary suffix.
            if (prefix is { } start && path is [var first, var last] && first == start && last == mark)
            {
                routeRead="exact-start";
                owned=mark;
                return true;
            }
            prefix=null;
            // FollowPath can consume its last waypoint before this framework callback.
            if (canFinish && path is { Count: 0 }) { routeRead="consumed";return true; }
            if (path is not [var point] || point != mark)
            {
                routeRead = path switch
                {
                    null => "unavailable",
                    [] => "empty",
                    [var other] => $"changed({other.X:R},{other.Y:R},{other.Z:R}) expectedY={mark.Y:R}",
                    _ => $"count={path.Count}"
                };
                return false;
            }
            routeRead="exact";
            owned = mark;
            return true;
        }

        private bool Release(bool atCenter = false)
        {
            if (owned is not { } mark) return true;
            try
            {
                // Some providers also cancel pending pathfinding on Path.Stop.
                if (game.PendingRoute) { owned=null;routeRead="other-pending";return false; }
                if (!CheckPath(mark, atCenter)) return false;
                if (owned == null) return true;
                owned = null;
                game.Stop();
                return game.CurrentPath is { Count: 0 };
            }
            catch
            {
                owned=null;
                return false;
            }
        }

        private void Finish(Phase result)
        {
            bool mayBeConsumed = Steering || approach.HasValue;
            Destination = null;
            State = result;
            if (!steeringBusy && !Release(mayBeConsumed)) State = Phase.RouteLost;
        }

        // Calls into other plugins can synchronously interrupt or unload this round.
        private bool CanContinue(Phase expected)
        {
            if (State == expected && !cancelRequested) return true;
            if (cancelRequested) Cancel();
            // A cancellation inside Walk may predate the first ownership read.
            if (!Active && owned != null && !Release()) State = Phase.RouteLost;
            return false;
        }

        private bool RetryApproach(long now,Vector3 point,Vector3 dest)
        {
            // Only a previously verified route followed by an idle provider
            // qualifies. An unreadable or replaced path is never reacquired.
            try
            {
                if(owned is { } path)
                {
                    if(game.PendingRoute){owned=null;return false;}
                    if(!CanContinue(Phase.Waiting) || !CheckPath(path,true) ||
                        !CanContinue(Phase.Waiting) || owned!=null || approachRetried)return false;
                    if(!game.CanWalk || !CanContinue(Phase.Waiting))return false;
                    approachRetryAt=now+200;
                    approachRetryFrom=point;
                    return false;
                }
                if(approachRetryAt==0 || approachRetried)return false;
                if(game.PendingRoute || !game.CanWalk || !CanContinue(Phase.Waiting) ||
                    Vector3.DistanceSquared(point,approachRetryFrom)>.25f)
                {approachRetryAt=0;return false;}
                if(now<approachRetryAt)return false;
                approachRetried=true;
                approachRetryAt=0;
                return game.ContactPoint==dest && CanContinue(Phase.Waiting);
            }
            catch
            {
                owned=null;
                approachRetryAt=0;
                return false;
            }
        }

        internal void Update(long now, Role selected, Frame frame)
        {
            if (!Active) return;
            if (updating || steeringBusy)
            {
                if (!frame.Alive || frame.Party.Zone != Territory || selected != role) Cancel();
                return;
            }
            updating = true;
            try { UpdateCore(now, selected, frame); }
            finally { updating = false; }
        }

        private void UpdateCore(long now, Role selected, Frame frame)
        {
            if (cancelRequested) { Cancel(); return; }
            if (now >= deadline && State is not (Phase.Selected or Phase.Confirmed))
            {
                if (State == Phase.Walking) RouteTrace("timeout", frame);
                Finish(State == Phase.Confirming ? Phase.Unconfirmed : Phase.Timeout);
                return;
            }

            var party = frame.Party;
            if (party.Zone != Territory || selected != role || party.Count is < 0 or > 8 ||
                (admitted.Self != 0 && party.Self != admitted.Self) ||
                (admitted.Count >= 2 && party.Count != admitted.Count) ||
                (admitted.Valid && !admitted.SameParty(party)))
            {
                Cancel();
                return;
            }
            if (!frame.Alive)
            {
                var phase=State;
                Cancel();
                // A click already sent is not proof of a clash. Resume only
                // steering in that case, with no second interaction window.
                if (phase is Phase.Waiting or Phase.Confirming or Phase.Confirmed or Phase.Selected)
                    fallen=phase==Phase.Confirming ? Phase.Selected : phase;
                return;
            }

            var point = frame.Position;
            if (frame.Ready && (!float.IsFinite(point.X) || !float.IsFinite(point.Y) ||
                                !float.IsFinite(point.Z) || point == default))
            {
                Cancel();
                return;
            }
            // Ground movement and arrival use the same XZ plane. Y only tags the path.
            var dx = point.X - Center.X;
            var dz = point.Z - Center.Z;
            bool atCenter = dx * dx + dz * dz <= 1f;
            if (State == Phase.Opening)
            {
                admitted = party;
                if (!party.Valid || !frame.Ready) return;
                if (!atCenter)
                {
                    bool canWalk = game.CanWalk;
                    if (!CanContinue(Phase.Opening)) return;
                    if (!canWalk) { Finish(Phase.NavBusy); return; }
                    var mark = Mark(Center);
                    State = Phase.Walking;
                    deadline = now + 12_000;
                    prefix=point;
                    game.Walk(mark);
                    // Path ownership authorizes Stop only. A failed read must not
                    // stop someone else's path or discard actual arrival.
                    bool claimed = CheckPath(mark);
                    if (CanContinue(Phase.Walking))
                        RouteTrace(claimed ? "walking" : "observe-only", frame);
                    return;
                }
                State = Phase.Targeting;
                deadline = now + 6_000;
            }

            if (!frame.Ready) { Cancel(); return; }
            if (frame.Clash && State==Phase.Waiting)
            {
                // Capture even a single observed frame before checking the path.
                // Leave the QTE to DR and keep the rest of this attempt alive.
                approach=null;
                contactPending=false;
                if(!Release(true))RouteTrace("clash-relinquished",frame);
                if(CanContinue(Phase.Waiting))Finish(Phase.Confirmed);
                return;
            }
            if (Destination is { } goal && (!frame.Combat || frame.Clash ||
                !CanSteerFrom(point,goal) ||
                Vector2.DistanceSquared(new(point.X, point.Z), goal) <= ArrivalSquared))
            {
                var phase = State;
                if (!Steer(now, point, null) || !CanContinue(phase)) return;
            }
            if (State is Phase.Selected or Phase.Confirmed) return;
            if (State == Phase.Walking)
            {
                if (owned is { } mark && !CheckPath(mark, atCenter))
                    RouteTrace("claim-lost", frame);
                if (!CanContinue(Phase.Walking)) return;
                // Nothing below may issue another MoveTo or reacquire a lost claim.
                // Keep sampling the local character until the original deadline.
                if (!atCenter) { letPathFinish=0;return; }
                if (owned != null)
                {
                    // Allow the provider to consume its final point at its own tolerance.
                    if (letPathFinish==0) letPathFinish=now+300;
                    if (now<letPathFinish) return;
                    // A final exact read guards Stop, even after a fresh successful poll.
                    if (!Release(true)) RouteTrace("release-unconfirmed", frame);
                    if (!CanContinue(Phase.Walking)) return;
                }
                RouteTrace("arrived", frame);
                if (!CanContinue(Phase.Walking)) return;
                State = Phase.Targeting;
                deadline = now + 6_000;
            }

            if (State == Phase.Targeting)
            {
                if (cancelRequested || !atCenter) { Cancel(); return; }
                var result = game.SelectBoss();
                if (!CanContinue(Phase.Targeting) || result == null) return;
                if (!result.Value) { Finish(Phase.Failed); return; }
                State = role == Role.Catch ? Phase.Waiting : Phase.Selected;
                nextContactScan = now;
                deadline = now + 600_000;
                return;
            }

            if (State == Phase.Confirming)
            {
                if (frame.Clash) { Finish(Phase.Confirmed); return; }
                if (retrySpent || clicked is not { } previous) return;
                // The successful event starts pulling us before 1271 appears.
                // Any displacement or lost event permanently disables a second click.
                if (!frame.Combat || point!=clickedFrom || game.ContactPoint!=previous)
                { retrySpent=true; return; }
                if (now<retryAt || !CanContinue(Phase.Confirming)) return;
                retrySpent=true;
                if (!game.CanWalk || !CanContinue(Phase.Confirming)) return;
                var again=game.FindContact();
                if (CanContinue(Phase.Confirming)) again?.Invoke();
                return;
            }

            if (!frame.Combat)
            {
                // Do not keep walking toward an interaction after combat has ended.
                contactPending=false;
                if (approach.HasValue)
                {
                    approach=null;
                    if (!Release(true)) RouteTrace("approach-relinquished",frame);
                }
                return;
            }
            if (now < nextContactScan) return;
            nextContactScan = now + 100;
            var spot=game.ContactPoint;
            if (!CanContinue(Phase.Waiting)) return;
            if (approach!=null && approach!=spot)
            {
                approach=null;
                approachRetryAt=0;
                approachRetried=false;
                // A replaced or unreadable route cannot be stopped. Stay in Waiting
                // so a later independent event can be considered once movement is idle.
                if (!Release(true)) { RouteTrace("approach-relinquished",frame); return; }
                if (!CanContinue(Phase.Waiting)) return;
            }
            contactPending = spot.HasValue;
            if (spot is { } dest)
            {
                if (Steering && (!Steer(now, point, null) || !CanContinue(Phase.Waiting))) return;
                var distance=Vector3.DistanceSquared(point,dest);
                if (!float.IsFinite(distance)) return;
                if (distance>1.0f)
                {
                    if (approach.HasValue)
                    {
                        if(!RetryApproach(now,point,dest))return;
                    }
                    else { approachRetryAt=0; approachRetried=false; }
                    if (!game.CanWalk || !CanContinue(Phase.Waiting)) return;
                    var mark=Mark(dest);
                    prefix=point;
                    approach=dest;
                    game.Walk(mark);
                    CheckPath(mark);
                    if (CanContinue(Phase.Waiting))
                        RouteTrace($"approach({dest.X:F2},{dest.Z:F2}) remaining={MathF.Sqrt(distance):F2}",frame);
                    return;
                }
                if (!Release(true) || !CanContinue(Phase.Waiting)) return;
                // A contact underfoot may coincide with someone else's route,
                // notably on a raise. Do not interrupt it by interacting.
                if (!game.CanWalk) return;
            }
            if (!CanContinue(Phase.Waiting)) return;
            var interact = game.FindContact();
            if (!CanContinue(Phase.Waiting) || interact == null) return;
            if (Steering)
            {
                if (!Steer(now, point, null) || !CanContinue(Phase.Waiting)) return;
                interact = game.FindContact();
                if (!CanContinue(Phase.Waiting) || interact == null) return;
            }
            approach=null; contactPending = false;
            State = Phase.Confirming;
            deadline = now + 12_000;
            clicked=spot;
            clickedFrom=point;
            retryAt=now+750;
            interact();
        }
    }

#if !BOZJA_CHECKS
    private sealed class Game : IGame
    {
        // Direct IPC reads distinguish an unavailable Navex provider from an idle path.
        private static ulong ReadNavexPlanId() =>
            DalamudServices.PluginInterface.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID").InvokeFunc();

        private static bool HasNavexProvider()
        {
            if (!Nav.IsPluginEnabled()) return false;
            var ready = DalamudServices.PluginInterface.GetIpcSubscriber<bool>("Navex.Nav.IsReady");
            var plan = DalamudServices.PluginInterface.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
            return ready.HasFunction && plan.HasFunction;
        }

        public bool PendingRoute
        {
            get
            {
                if (Nav.IsNavPathfindInProgress) return true;
                ulong id = ReadNavexPlanId();
                return id != 0 && NavexIPC.GetPlanInfo(id).State == NavexIPC.PlanState.Planning;
            }
        }
        public bool InsideArena(Vector2 p, float inset = 1.5f) => ArenaMath.Inside(p, inset);
        public bool CanWalk
        {
            get
            {
                try
                {
                    return HasNavexProvider() && Nav.IsPathfindMovementAllowed &&
                        !PendingRoute && Nav.PathWayPointCount == 0 &&
                        CurrentPath is { Count: 0 };
                }
                catch { return false; }
            }
        }

        // Explicit 0.25f tolerance matches vnavmesh default and stays below ArrivalSquared (0.35f).
        public void Walk(Vector3 point) => Nav.PathfindWithPath([point], false, 0.25f);
        public IReadOnlyList<Vector3>? CurrentPath
        {
            get
            {
                try
                {
                    if (!HasNavexProvider()) return null;
                    if (Nav.IsCustomPathRunning)
                    {
                        var custom = Nav.PathfindWayPoints;
                        if (custom.Count != 0) return custom;
                        ContactTrace("path-read inconsistent custom-running count=0");
                        return null;
                    }
                    ulong planId = ReadNavexPlanId();
                    if (planId != 0)
                    {
                        var info = NavexIPC.GetPlanInfo(planId);
                        if (info.State is NavexIPC.PlanState.Planning or NavexIPC.PlanState.Ready
                            or NavexIPC.PlanState.Moving or NavexIPC.PlanState.Paused)
                        {
                            if (info.Waypoints.Count != 0) return info.Waypoints;
                            ContactTrace($"path-read inconsistent navex state={info.State} count=0");
                            return null;
                        }
                    }
                    if (Nav.IsPathfindRunning || Nav.PathWayPointCount != 0)
                    {
                        ContactTrace($"path-read inconsistent running={Nav.IsPathfindRunning} count={Nav.PathWayPointCount}");
                        return null;
                    }
                    return Array.Empty<Vector3>();
                }
                catch (Exception ex) { ContactTrace($"path-read failure={ex.GetType().Name}"); return null; }
            }
        }
        public void Stop() => Nav.StopPathfind();

        public bool? SelectBoss()
        {
            foreach (var obj in DalamudServices.ObjectTable)
            {
                if (obj is not IBattleNPC npc || !npc.IsValid() || npc.ObjectKind != ObjectKind.BattleNpc ||
                    !Boss(npc.DataID, npc.NameID, npc.IsTargetable, !npc.IsDead && npc.CurrentHp > 0)) continue;
                var id = npc.GameObjectID;
                if (TargetManager.Target?.GameObjectID == id) return true;
                TargetManager.Target = npc;
                return TargetManager.Target?.GameObjectID == id;
            }
            return null;
        }

        private long nextContact52, nextContact55;
        private static void ContactTrace(string message)
        {
            try { DebugOutput.Info($"[BozjaDuo {Revision}] {message}"); }
            catch (Exception) { }
        }
        public Vector3? ContactPoint
        {
            get
            {
                var p=DalamudServices.ObjectTable.LocalPlayer;
                if (p==null || !p.IsValid()) return null;
                Vector3? choice=null;
                float best=float.PositiveInfinity;
                foreach(var obj in DalamudServices.ObjectTable)
                {
                    if(obj is not IEventObj || !obj.IsValid() || obj.ObjectKind!=ObjectKind.EventObj ||
                        !Contact(obj.DataID,obj.IsTargetable,true)) continue;
                    Vector3 dest=obj.Position;
                    float d=Vector3.DistanceSquared(p.Position,dest);
                    if (d<best && Vector3.DistanceSquared(dest,Center)<64f) { best=d; choice=dest; }
                }
                return choice;
            }
        }
        public Action? FindContact()
        {
            if (ContactPoint is not { } nearest || DalamudServices.ObjectTable.LocalPlayer is not { } self ||
                !self.IsValid() || Vector3.DistanceSquared(self.Position,nearest)>1f) return null;
            long now = Environment.TickCount64;
            foreach (var obj in DalamudServices.ObjectTable)
            {
                if (obj is not IEventObj || !obj.IsValid() || obj.ObjectKind != ObjectKind.EventObj ||
                    !Contact(obj.DataID, obj.IsTargetable, true)) continue;
                if (obj.Position!=nearest) continue;
                uint data = obj.DataID;
                bool reachable = obj.IsReachable();
                ref long nextReport = ref (data == 2011052 ? ref nextContact52 : ref nextContact55);
                if (reachable || now >= nextReport)
                {
                    nextReport = now + 1_000;
                    string location = "distance=?";
                    try
                    {
                        if (DalamudServices.ObjectTable.LocalPlayer is { } actor && actor.IsValid())
                        {
                            var p = actor.Position;
                            var d = Vector3.Distance(p, obj.Position);
                            location = $"position=({p.X:F2},{p.Z:F2}) distance={d:F2}";
                        }
                    }
                    catch (Exception) { }
                    ContactTrace($"contact={data} reachable={reachable} {location}");
                }
                if (reachable) return () =>
                {
                    // The return value describes the local dispatch only. Phase.Confirmed
                    // still requires the separate 1271 status on our own character.
                    bool? result = null;
                    try { result = obj.Interact(); }
                    finally { ContactTrace($"contact={data} attempted=true returned={result?.ToString() ?? "exception"}"); }
                };
            }
            return null;
        }

        // Framework thread, on explicit diagnostic request only. No player names or IDs.
        internal static unsafe string PartyDiagnostic()
        {
            var player = DalamudServices.PlayerState;
            string status = $"loaded={player.IsLoaded} self={player.ContentId != 0} local={DalamudServices.PartyList.Length}";
            if (!player.IsLoaded) return status;
            var proxy = InfoProxyCrossRealm.Instance();
            if (proxy == null) return status + " proxy=absent";
            var groups = proxy->CrossRealmGroups;
            int mine = proxy->LocalPlayerGroupIndex;
            int members = mine >= 0 && mine < groups.Length ? groups[mine].GroupMemberCount : -1;
            int named = 0, self = 0, leaders = 0, jobs = 0;
            if (members is >= 1 and <= 8)
            {
                var entries = groups[mine].GroupMembers;
                for (int i = 0; i < members && i < entries.Length; ++i)
                {
                    var entry = entries[i];
                    if (entry.ContentId != 0) named++;
                    if (player.ContentId != 0 && entry.ContentId == player.ContentId) self++;
                    if (entry.IsPartyLeader) leaders++;
                    if (entry.ClassJobId != 0) jobs++;
                }
            }
            var r = Party();
            return status + $" cross={LocalPlayerState.IsInCrossRealmParty} alliance={InfoProxyCrossRealm.IsAllianceRaid()}" +
                $" flags={proxy->IsCrossRealm}/{proxy->IsInCrossRealmParty} groups={proxy->GroupCount} ownGroup={mine}" +
                $" slots={members} ids={named} selfMatches={self} jobs={jobs} leaders={leaders}" +
                $" realmCount={InfoProxyCrossRealm.GetPartyMemberCount()} omenCount={OmenTools.OmenService.GameState.PartyMemberCount}" +
                $" leaderFlag={LocalPlayerState.IsPartyLeader} result={r.Count}/{r.Valid}/{r.HasLeader}/{r.IsLeader}";
        }

        internal static Roster Party() => ReadParty(0, out _);

        // Names are copied only for a requested member, never retained as game references.
        internal static (string Name, uint HomeWorld, uint Job)? PartyMember(ulong cid)
        {
            if (cid == 0) return null;
            var player = DalamudServices.PlayerState;
            if (!player.IsLoaded) return null;
            if (cid == player.ContentId)
                return (player.CharacterName, player.HomeWorld.RowId, player.ClassJob.RowId);
            var party = ReadParty(cid, out var member);
            return party.Valid && party.Contains(cid) ? member : null;
        }

        private static unsafe Roster ReadParty(ulong query,
            out (string Name, uint HomeWorld, uint Job)? detail)
        {
            detail = null;
            var state = DalamudServices.PlayerState;
            uint zone = DalamudServices.ClientState.TerritoryType;
            ulong self = state.IsLoaded ? state.ContentId : 0;
            if (self == 0 || InfoProxyCrossRealm.IsAllianceRaid()) return new(zone, self, 0, 0, 0);

            // As in OmenTools, use the active party source. Never fall back to a stale
            // local party when the cross-world group is still being populated.
            bool cross = LocalPlayerState.IsInCrossRealmParty;
            var local = DalamudServices.PartyList;
            int count = cross ? InfoProxyCrossRealm.GetPartyMemberCount() : local.Length;
            if (count is < 2 or > 8) return new(zone, self, count, 0, 0);

            Span<ulong> ids = stackalloc ulong[count];
            int leaderIndex = -1;
            if (cross)
            {
                for (int i = 0; i < count; i++)
                {
                    var entry = InfoProxyCrossRealm.GetGroupMember((uint)i);
                    if (entry == null) return new(zone, self, count, 0, 0);
                    ids[i] = entry->ContentId;
                    if (entry->IsPartyLeader) leaderIndex = leaderIndex == -1 ? i : -2;
                    if (query != 0 && query == ids[i])
                        detail = (entry->NameString, entry->HomeWorld > 0 ? (uint)entry->HomeWorld : 0,
                            entry->ClassJobId);
                }
            }
            else
            {
                leaderIndex = unchecked((int)local.PartyLeaderIndex);
                for (int i = 0; i < count; i++)
                {
                    var entry = local[i];
                    if (entry == null) return new(zone, self, count, 0, 0);
                    ids[i] = entry.ContentId;
                    if (query != 0 && query == ids[i])
                        detail = (entry.Name.TextValue, entry.World.RowId, entry.ClassJob.RowId);
                }
            }
            return Roster.FromIds(zone, self, ids, leaderIndex, LocalPlayerState.IsPartyLeader);
        }

        internal static bool Combat => DalamudServices.Condition[ConditionFlag.InCombat];

        internal static Frame Sample(Phase phase)
        {
            var player = DalamudServices.ObjectTable.LocalPlayer;
            bool valid = player != null && player.IsValid();
            bool ready = valid && !DalamudServices.Condition[ConditionFlag.BetweenAreas] &&
                !DalamudServices.Condition[ConditionFlag.BetweenAreas51];
            if (phase == Phase.Opening)
                ready &= !DalamudServices.Condition[ConditionFlag.WatchingCutscene] &&
                         !DalamudServices.Condition[ConditionFlag.OccupiedInCutSceneEvent];
            return new(Party(), valid ? player!.Position : default,
                valid ? !player!.IsDead && player.CurrentHp > 0 : phase == Phase.Opening, ready, Combat,
                valid && (phase is Phase.Waiting or Phase.Confirming) && player!.StatusList.HasStatus(1271));
        }
    }

#endif

    // Per-frame values only. Never retain SDK object references or a span across Sample calls.
    internal readonly record struct HazardPlayer(
        ulong Id, Vector3 Position, float Rotation, float Radius, bool Dead);

    internal readonly record struct HazardActor(
        ulong Id, uint DataId, uint NameId, Vector3 Position, float Rotation, float Radius,
        ulong Target, bool Targetable, bool Dead, uint Action, float Remaining, float Total,
        ulong CastTarget, Vector3? Ground)
    {
        internal bool IsBattle { get; init; }
        internal float? CastRotation { get; init; }
        internal uint Sequence { get; init; }
        internal bool Parrying { get; init; }
    }

    internal sealed class HazardObserver
    {
        private HazardActor[] actors = Array.Empty<HazardActor>();
        private readonly HazardPlayer[] party = new HazardPlayer[7];
        private int actorCount, partyCount;

        internal HazardPlayer Self { get; private set; }
        internal ReadOnlySpan<HazardPlayer> Party => party.AsSpan(0, partyCount);
        internal ReadOnlySpan<HazardActor> Actors => actors.AsSpan(0, actorCount);

        private static bool Finite(Vector3 p) =>
            float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);

        // Called only with a fresh row for a live Action cast. OmenTools returns -1
        // for current == 0. Ground carries the reported point, not an inferred AoE kind.
        internal static HazardActor WithCast(in HazardActor row, uint action, float current, float total,
            ulong target, Vector3 ground, float rotation, uint sequence)
        {
            if (action == 0 || !float.IsFinite(current) || !float.IsFinite(total) || total <= 0)
                return row;
            return row with
            {
                Action = action, Remaining = total - Math.Clamp(current, 0f, total), Total = total,
                CastTarget = target, Ground = Finite(ground) && ground != Vector3.Zero ? ground : null,
                CastRotation = float.IsFinite(rotation) ? rotation : null, Sequence = sequence
            };
        }

#if !BOZJA_CHECKS
        private static bool Ready(ulong owner) =>
            InventoryPort.Same(owner) && DalamudServices.ClientState.TerritoryType == Territory &&
            GameState.IsTerritoryLoaded && GameState.ContentFinderCondition == DutyPort.FinderId &&
            !GameState.IsDutyCompleted;

        private static bool TryPlayer(IPlayerCharacter p, out HazardPlayer value)
        {
            value = new(p.GameObjectID, p.Position, p.Rotation, p.HitboxRadius, p.IsDead || p.CurrentHp == 0);
            return value.Id is not (0 or 0xE0000000) && Finite(value.Position) &&
                float.IsFinite(value.Rotation) && float.IsFinite(value.Radius) && value.Radius >= 0;
        }
#endif

        // Framework thread only. owner is the content ID. All exposed IDs are game object IDs.
        internal bool Sample(ulong owner)
        {
            Self = default;
            actorCount = partyCount = 0;
#if BOZJA_CHECKS
            return false;
#else
            if (!Ready(owner)) return false;
            var table = DalamudServices.ObjectTable;
            var local = table.LocalPlayer;
            if (local == null || !local.IsValid() || !TryPlayer(local, out var me)) return false;
            int length = table.Length;
            if (length <= 0) return false;
            if (actors.Length < length) actors = new HazardActor[length];
            int n = 0, m = 0;
            for (int i = 0; i < length; i++)
            {
                var obj = table[i];
                if (obj == null || !obj.IsValid()) continue;
                if (obj is IPlayerCharacter player)
                {
                    if (m < party.Length && player.GameObjectID != me.Id &&
                        (player.StatusFlags & StatusFlags.PartyMember) != 0 && TryPlayer(player, out var peer))
                        party[m++] = peer;
                    continue;
                }

                // Helpers can be untargetable, have no HP or have a non-entity object ID.
                var position = obj.Position;
                float rotation = obj.Rotation, radius = obj.HitboxRadius;
                if (!Finite(position) || !float.IsFinite(rotation)) continue;
                var battle = obj as IBattleChara;
                var row = new HazardActor(obj.GameObjectID, obj.DataID, (obj as ICharacter)?.NameID ?? 0,
                    position, rotation, float.IsFinite(radius) && radius >= 0 ? radius : 0,
                    obj.TargetObjectID, obj.IsTargetable, obj.IsDead, 0, 0, 0, 0, null)
                    { IsBattle = battle != null, Parrying = battle!=null && obj.DataID==11589 && battle.StatusList.HasStatus(680) };
                if (battle is { IsCasting: true, CastActionType: BzGame.ActionType.Action })
                    row = WithCast(row, battle.CastActionID, battle.CurrentCastTime, battle.TotalCastTime,
                        battle.CastTargetObjectID, battle.CastTargetLocation, battle.CastRotation, battle.CastSourceSequence);
                actors[n++] = row;
            }

            if (!Ready(owner) || table.LocalPlayer?.GameObjectID != me.Id) return false;
            Self = me;
            actorCount = n;
            partyCount = m;
            return true;
#endif
        }
    }

    // XZ world plane. FF14 yaw zero points along positive Z.
    internal static class ArenaMath
    {
        private static bool Finite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);
        private static Vector2 Invalid => new(float.NaN, float.NaN);

        internal static bool Inside(Vector2 p, float inset = 1.5f)
        {
            if (!Finite(p) || !float.IsFinite(inset) || inset < 0f || inset > 20f) return false;
            float bound = 20f - inset;
            return MathF.Abs(p.X - 35f) <= bound && MathF.Abs(p.Y + 683f) <= bound;
        }

        // Distances are in yalms. Zero is contact. Unsupported actions do not create a hazard.
        internal static float Gap(uint action, Vector2 source, float angle, Vector2 point)
        {
            if (action is not (19636 or 19637 or 19638 or 19654 or 19655 or 19653 or 19656 or
                (>= 19666 and <= 19670) or 19691 or 19684 or 19687 or 19689 or 19696))
                return float.PositiveInfinity;
            Vector2 d = point - source;
            float r2 = d.LengthSquared();
            if (!float.IsFinite(r2)) return float.NegativeInfinity;
            if (action == 19653) return MathF.Sqrt(r2) - 10f;
            if (action == 19656)
            {
                float r = MathF.Sqrt(r2);
                return MathF.Max(10f - r, r - 40f);
            }
            if (!float.IsFinite(angle)) return float.NegativeInfinity;
            float s = MathF.Sin(angle), c = MathF.Cos(angle);
            float side = MathF.Abs(d.X * c - d.Y * s);
            float forward = d.X * s + d.Y * c;
            return action switch
            {
                // Varis first cleaves a 5 x 8 strip. Its later helper extends to 50.
                19637 or 19654 => Line(side, forward, 5f, 4f),
                19636 or 19638 or 19655 => Line(side, forward, 50f, 4f),
                19691 => Line(side, forward, 75f, 1f),
                // Sine and cosine of the half-angle. The 210-degree fan includes part of the rear.
                >= 19666 and <= 19670 => Fan(side, forward, r2, 50f, .9659258263f, -.2588190451f),
                19684 => Fan(side, forward, r2, 50f, .0871557427f, .9961946981f),
                19687 or 19689 => Fan(side, forward, r2, 50f, .1950903220f, .9807852804f),
                // Citius is a shared buster. The caller chooses whether it should be avoided.
                19696 => Fan(side, forward, r2, 60f, .7071067812f, .7071067812f),
                _ => float.PositiveInfinity
            };
        }

        private static float Line(float side, float forward, float length, float halfWidth)
        {
            float x = side - halfWidth;
            float z = MathF.Max(-forward, forward - length);
            return x > 0f && z > 0f ? MathF.Sqrt(x * x + z * z) : MathF.Max(x, z);
        }

        private static float Fan(float side, float forward, float r2, float radius, float sinHalf, float cosHalf)
        {
            // Mirror onto the right half-plane. The closest straight edge is a finite
            // segment, so points behind its vertex and beyond its tip use endpoint distance.
            float t = Math.Clamp(side * sinHalf + forward * cosHalf, 0f, radius);
            float x = side - t * sinHalf, z = forward - t * cosHalf;
            float edge = MathF.Sqrt(x * x + z * z);
            if (side * cosHalf > forward * sinHalf) return edge;
            return MathF.Max(MathF.Sqrt(r2) - radius, -edge);
        }

        internal static Vector2 Push(Vector2 source, Vector2 p, float dist = 10f)
        {
            Vector2 d = p - source;
            float length = d.Length();
            if (!float.IsFinite(length) || length <= 0f || !float.IsFinite(dist) || dist < 0f) return Invalid;
            Vector2 result = p + (d / length) * dist;
            return Finite(result) ? result : Invalid;
        }

        internal static Vector2 At(Vector2 start, Vector2 goal, float seconds, float speed = 5.8f, float delay = .28f)
        {
            if (!Finite(start) || !Finite(goal) || !float.IsFinite(seconds) ||
                !float.IsFinite(speed) || !float.IsFinite(delay) || speed < 0f || delay < 0f) return Invalid;
            if (seconds <= delay || speed == 0f) return start;
            Vector2 delta = goal - start;
            float length = delta.Length();
            if (!float.IsFinite(length)) return Invalid;
            float travel = (seconds - delay) * speed;
            return length <= travel ? goal : start + delta * (travel / length);
        }
    }

    // 19671 only starts charging. The 19674 hit has no usable cast bar.
    // Require a nearly completed charge cast AND the next observed Varis cast.
    internal sealed class ShockWindow
    {
        private long start,last;
        private ulong source;
        private bool closing;
        private uint follow;
        internal void Reset() { source=0;closing=false;follow=0;start=last=0; }

        internal static bool Danger(Vector3 boss,Vector3 here)
        {
            var center=new Vector2(Center.X,Center.Z);
            var from=new Vector2(boss.X,boss.Z);
            var at=new Vector2(here.X,here.Z);
            var delta=at-from;
            if(!(Vector2.DistanceSquared(center,from)<=2.25f) ||
               !(delta.LengthSquared()>0.01f) ||
               !ArenaMath.Inside(at,.01f))return false;
            // CN Knockback row 156 displaces 12 yalms. Reserve 1.5 for the fence.
            return !ArenaMath.Inside(ArenaMath.Push(from,at,12f));
        }
        internal bool Observe(long now,ulong id,uint cast,float current,float total)
        {
            if(source!=0 && (id!=source || now<last || now-last>1500 || now-start>33_000))Reset();
            if(id is 0 or 0xE0000000 || cast is 19672 or 19673) {Reset();return false;}
            last=now;
            if(cast==19671)
            {
                if(!(total is >=4.3f and <=5.3f && current>=0 && current<=total+0.4f))return false;
                long since=now-(long)(MathF.Min(current,total)*1000);
                if(source==0 || Math.Abs(since-start)>650)
                {
                    Reset();
                    if(current>total-1)return false;
                    source=id;last=now;start=since;
                }
                else if(current>=total-.6f)closing=true;
                return false;
            }
            if(source==0 || !closing)return false;
            long elapsed=now-start;
            if((cast is 19658 or 19690) && current is >=0 and <=7 &&
               total is >=1.3f and <=6.3f && current<=total+.4f &&
               elapsed-current*1000 is >=7200 and <=9000)
                follow=cast;
            // Early shock follows 19658 by ~24 s, late shock follows 19690 by ~23 s.
            // Earliest request leaves <5 s to impact. Never send in the final 0.8 s.
            return follow!=0 && elapsed is >=27_650 and <=30_650;
        }
        internal static bool Weave(uint job,bool casting,bool queued,float animation,float gcdLeft) =>
            !casting && !queued && animation==0 &&
            (ShockAction(job) switch {7559=>true,7548=>gcdLeft is >=.75f and <=3f,_=>false});
    }

    // Passive evidence only. A navigation goal is not proof of movement ownership.
    internal sealed class FenceTrace
    {
        private long until,last,nextLog;
        private bool locked,stunned;
        private int zone,deepest;
        private Vector2 previous;
        private Vector2? previousGoal;
        private (bool? nav,bool? forced,bool? requested,string side)? flags;
        internal void Reset()
        {
            until=last=nextLog=0;
            locked=stunned=false;
            flags=null;previousGoal=null;zone=deepest=0;
        }
        private static float Margin(Vector2 p) =>
            20f-MathF.Max(MathF.Abs(p.X-Center.X),MathF.Abs(p.Y-Center.Z));
        internal bool Sample(long now,Vector2 here,bool bound,bool stun)
        {
            float gap=Margin(here);
            if(!(gap>=-14f)){Reset();return false;}
            if(now<last || now-last>600) Reset();
            last=now;
            // Re-arm on 2285 removal, even if an earlier wall crossing expired.
            int band=gap<0?3:gap<=1?2:gap<=3?1:0;
            bool changed=bound!=locked || stun!=stunned || band!=zone;
            if(gap>=4)deepest=0;
            if(bound!=locked || stun!=stunned && gap<=4 || band>deepest)
                until=now+1800;
            deepest=Math.Max(deepest,band);
            zone=band;locked=bound;stunned=stun;
            if(changed)nextLog=0;
            if(until>now)return true;
            flags=null;
            return false;
        }
        internal static string Direction(Vector2 here,Vector2? target,bool available)
        {
            if(!available)return "?";
            if(target is not {} goal)return "none";
            // A 50y fan may cause an outward goal beyond the 40y square.
            // This is a diagnostic bound only. ArenaMath.Inside stays unchanged.
            if(!(Margin(goal)>=-30f) || !(Margin(here)>=-14f))return "?";
            // Do not call parallel motion, a far opposite wall or a return from outside a push.
            static bool Cross(float a,float b) => MathF.Abs(a)>=17f &&
                MathF.Sign(a)*b>=20f && MathF.Sign(a)*(b-a)>.05f;
            if(Cross(here.X-Center.X,goal.X-Center.X) || Cross(here.Y-Center.Z,goal.Y-Center.Z))
                return "out";
            if(Margin(goal)<0)return "other";
            return Margin(goal)>Margin(here)+.05f?"in":"inside";
        }
        internal bool Emit(long now,Vector2 here,Vector2? goal,bool available,bool? nav,bool? forced,bool? requested,out string side)
        {
            side=Direction(here,goal,available);
            var current=(nav,forced,requested,side);
            bool retarget=previousGoal is {} a && goal is {} b && Vector2.DistanceSquared(a,b)>=.25f;
            if(flags==current && !retarget && now<nextLog && Vector2.DistanceSquared(previous,here)<.16f)return false;
            previous=here;previousGoal=goal;flags=current;nextLog=now+500;
            return true;
        }
    }

    // Varis, duty 913 only. All locations are world XZ. Sample at most ten times per second.
    internal sealed class VarisPlanner
    {
        private static readonly Vector2 Origin = new(35, -683);
        private readonly record struct Shape(uint Action, Vector2 Source, float Angle, float Seconds);
        private readonly Shape[] shapes = new Shape[48];
        private int count, columns;
        private readonly Dictionary<ulong, long> firstSeen = new();
        private readonly HashSet<ulong> finished = new();
        private readonly HashSet<ulong> casting = new();
        private readonly StackWindow stacks=new();
        private int partnerSide;
        private ulong openingBoss;
        private long altiusAt,openingUntil;
        private Vector2 openingAxis;
        private bool paired;
        private long lastTick, spreadFrom, knockFrom, parryFrom, parryUntil;
        private ulong shieldOwner;
        private long shieldSeen;
        private void ForgetShield()
        {
            shieldOwner=0;shield=0;
            shieldSeen=spreadFrom=knockFrom=parryFrom=parryUntil=0;
        }
        private bool counter;
        internal bool Counter => counter;
        private float PushDistance => counter?10f:12f;
        private uint shield;
        private Vector2? lastGoal;
        private Vector2 captain, aim, roleAnchor;
        private float aimDistance;
        private bool aimKnown, spread, knock, bossLocked, separate, front;
        private ulong threat;
        private uint bossCast;
        private float bossFace;
        internal bool Front => separate && front;
        internal bool Behind => separate && !front;
        internal float FirstAngle
        {
            get { for(int i=0;i<count;i++)if(shapes[i].Action==Soonest)return shapes[i].Angle;return float.NaN; }
        }
        internal ulong Threat => threat;
        private float nearTime;
        internal int Count => count;
        internal int Lines { get; private set; }
        internal int GapX { get; private set; }
        internal uint Soonest { get; private set; }
        internal bool BackToCenter { get; private set; }
        internal bool Spreading => spread;
        internal bool Knockback => knock;
        private static Vector2 XZ(Vector3 p) => new(p.X, p.Z);
        internal void Reset()
        {
            stacks.Reset();partnerSide=0;paired=false;
            openingBoss=0;altiusAt=openingUntil=0;openingAxis=default;
            lastTick=0;ForgetShield();counter=false;lastGoal=null;
            firstSeen.Clear(); finished.Clear(); casting.Clear();
            count=columns=Lines=GapX=0; Soonest=0; spread=knock=BackToCenter=false;
        }
        internal void AfterHitch(long now)
        {
            // The .36 first pull stalled 2396/2640ms during the short Ignis cast.
            // Forget every path, direction and hazard. Retain only the earlier boss ID
            // and Altius time until the next sample rechecks the live boss and both helpers.
            ulong id=openingBoss;
            long at=altiusAt;
            bool keep=id!=0 && shield==0 && openingUntil==0 && lastTick>0 &&
                now-lastTick is >1000 and <=3200 && now-at is >=35_000 and <=43_000;
            // A frame hitch loses the route but not a recent charge timestamp.
            // Only a new sample of the same live boss can use it.
            var old=shieldOwner;var seen=shieldSeen;var type=shield;var shockAt=knockFrom;var counterAt=parryFrom;
            bool recent=old!=0 && lastTick>0 && now-lastTick is >1000 and <=6500 && now-seen is >=0 and <=6500 &&
                (type==19671 && now-shockAt is >=0 and <=33200 ||
                 type==19673 && now-counterAt is >=0 and <=34500);
            Reset();
            if(keep){openingBoss=id;altiusAt=at;lastTick=now;}
            if(recent){shieldOwner=old;shieldSeen=seen;shield=type;knockFrom=shockAt;parryFrom=counterAt;lastTick=now;}
        }
        private void Add(uint action, Vector2 src, float yaw, float when)
        {
            if (count>=shapes.Length || !float.IsFinite(when) || !float.IsFinite(yaw) ||
                !float.IsFinite(src.X) || !float.IsFinite(src.Y)) return;
            shapes[count++] = new(action,src,yaw,MathF.Max(0,when));
            if (when < nearTime) { nearTime=when; Soonest=action; }
            if (action!=19636) return;
            Lines++;
            int i=StackWindow.North(src,yaw);
            if(i>=0)columns |= 1 << i;
        }
        private static bool Ranged(uint job) => job is 5 or 6 or 7 or 23 or 24 or 25 or 26 or 27 or 28
            or 31 or 33 or 35 or 36 or 38 or 40 or 42;
        private void Sample(long now,ReadOnlySpan<HazardActor> actors,Role role,uint job,ulong target)
        {
            count=columns=Lines=GapX=0; Soonest=0; nearTime=99;
            captain=aim=Origin; aimKnown=separate=bossLocked=false;threat=0;bossCast=0;bossFace=0;
            bool ranged=Ranged(job), boss=false, chosen=false;
            float radius=3f;
            // A missing sample is not proof of a new actor. Never project a push without
            // a fresh owner position, and retain only the original clock for a short gap.
            if(shieldOwner!=0 && now-shieldSeen is <0 or >6500)ForgetShield();
            ulong source=0;
            long? lineAt=null,circleAt=null;
            float lineYaw=0;
            foreach(ref readonly var actor in actors)
            {
                var pos=XZ(actor.Position);
                if (!ArenaMath.Inside(pos,0) && !(Vector2.DistanceSquared(pos,Origin)<80f*80f)) continue;
                if(actor.DataId==11589 && actor.Dead && actor.Id==shieldOwner)ForgetShield();
                if(actor.DataId==11589 && !actor.Dead && actor.Targetable)
                {
                    if(actor.NameId==9341)
                    {
                        stacks.Boss(now,actor.Id,actor.Action,actor.Total-actor.Remaining,actor.Total);
                        if(actor.Id is not (0 or 0xE0000000))
                        {
                            source=actor.Id;
                            // A new 680 must never adopt a charge sampled from someone else.
                            if(shieldOwner!=0 && source!=shieldOwner)ForgetShield();
                            shieldSeen=now;
                        }
                        if(source!=0 && source==actor.Id && actor.Parrying)
                        {
                            shieldOwner=source;
                            // In-flight hits can still trigger 19677 after the last frame of 680.
                            parryUntil=now+1650;
                        }
                        if(source!=0 && shield==0 && actor.Action==19658 &&
                            actor.Total is >=5.45f and <=5.95f && actor.Remaining>=0 && actor.Remaining<=actor.Total)
                        {
                            openingBoss=source;
                            altiusAt=now-(long)((actor.Total-actor.Remaining)*1000f);
                            openingUntil=0;
                        }
                    }
                    boss=true; captain=pos;bossFace=actor.Rotation;bossCast=actor.Action;
                    threat=bossCast==19696 && actor.CastTarget is not (0 or 0xE0000000) && actor.CastTarget!=actor.Id
                        ? actor.CastTarget : actor.Target;
                    if(!chosen) { aim=pos; radius=actor.Radius; }
                }
                if(actor.Id==target && target!=0 && actor.Targetable && !actor.Dead &&
                    actor.DataId is 11589 or 11595 or 11596 or 11598 or 11692)
                { aim=pos; radius=actor.Radius; chosen=true; }
                if (actor.DataId==11592 && actor.Id is not (0 or 0xE0000000))
                {
                    if(actor.Action==19636) casting.Add(actor.Id);
                    else if(casting.Remove(actor.Id)) finished.Add(actor.Id);
                    if(!firstSeen.TryGetValue(actor.Id,out var start)) firstSeen[actor.Id]=start=now;
                    // Ghost swords appear before the visible cast. A cast overrides this forecast.
                    if(actor.Action==0 && !finished.Contains(actor.Id) && now-start<15_500)
                        Add(19636,pos,actor.Rotation,MathF.Max(2f,9f-(now-start)*.001f));
                }
                if(actor.Action==0)continue;
                float yaw=actor.CastRotation??actor.Rotation;
                // Both early helpers start together at center. Do not infer this
                // spread from a single cast or reuse it after any gunshield.
                if(actor.Action is 19638 or 19653 && actor.Total is >=4.45f and <=4.95f &&
                    actor.Remaining>=0 && actor.Remaining<=actor.Total && Vector2.DistanceSquared(pos,Origin)<.25f)
                {
                    long began=now-(long)((actor.Total-actor.Remaining)*1000f);
                    if(actor.Action==19638 && actor.DataId==11593 && actor.NameId==9361 && float.IsFinite(yaw))
                    {lineAt=began;lineYaw=yaw;}
                    if(actor.Action==19653 && actor.DataId==9020 && actor.NameId==9341)circleAt=began;
                }
                switch(actor.Action)
                {
                    case 19637: case 19654:
                    case 19636: case 19638: case 19655: case 19653: case 19656:
                    case >=19666 and <=19670: case 19691: case 19684: case 19687: case 19689:
                        Add(actor.Action,pos,yaw,actor.Remaining);break;
                    case 19671: case 19672: case 19673:
                        if(actor.DataId==11589 && actor.NameId==9341 && source!=0 && source==actor.Id &&
                           (actor.Action!=shield || source!=shieldOwner || now-Math.Max(parryFrom,Math.Max(spreadFrom,knockFrom))>45_000))
                        {
                            shieldOwner=source;shield=actor.Action;
                            long start=now;
                            if(actor.Total is >=4.3f and <=5.3f && actor.Remaining>=0 && actor.Remaining<=actor.Total)
                                start-=(long)MathF.Round((actor.Total-actor.Remaining)*1000f);
                            spreadFrom=shield==19672?now:0;knockFrom=shield==19671?start:0;
                            parryFrom=shield==19673?start:0;
                        }
                        break;
                }
            }
            if(!boss)stacks.Reset();
            bool liveShield=source!=0 && source==shieldOwner;
            if(!liveShield && shield==19672)ForgetShield();
            if(source!=openingBoss || shield!=0 || now-altiusAt>55_000)
            {openingBoss=0;openingUntil=0;}
            else if(source!=0 && lineAt is {} line && circleAt is {} circle &&
                Math.Abs(line-circle)<=250 && line-altiusAt is >=43_000 and <=48_000)
            {
                // First Festina Lente markers resolve 5.03–6.31s after the line starts.
                openingUntil=line+6600;
                openingAxis=new(MathF.Cos(lineYaw),-MathF.Sin(lineYaw));
            }
            aimKnown=chosen||boss;
            bossLocked=boss && (!chosen || Vector2.DistanceSquared(captain,aim)<.25f);
            aimDistance=Math.Clamp(radius,.5f,7f)+(ranged?21.5f:2.1f);
            if (BitOperations.PopCount((uint)columns)==4) GapX=19+8*BitOperations.TrailingZeroCount((uint)(31^columns));
            spread=spreadFrom>0 && now-spreadFrom is  >=14_000 and <=21_800;
            // 19673 -> 19675/19676 at +26.25s -> 680 at +27.16s.
            // Plan for 19677 even if the rotation has already cleared its target.
            counter=liveShield && (parryUntil>now || shield==19673 && now-parryFrom is >=21_000 and <=34_500);
            knock=counter || liveShield && shield==19671 && now-knockFrom is >=21_000 and <=33_200;
            roleAnchor=captain+new Vector2(0,role==Role.Catch?-4.8f:4.8f);
        }
        // Keep the current aggro holder on a single side of the boss. During a
        // buster the safe side follows the actual cast target, even after a swap.
        private void Formation(in HazardPlayer self,ReadOnlySpan<HazardPlayer> peers,Role role,uint job)
        {
            if(!bossLocked || spread || knock || GapX!=0 || count!=0 || BackToCenter ||
               bossCast is not (0 or 19696) || peers.IsEmpty)return;
            bool alive=false;
            var holder=default(Vector2);
            bool haveHolder=false;
            foreach(ref readonly var p in peers)
            {
                if(p.Dead)continue;
                alive=true;
                if(threat!=0 && p.Id==threat){holder=XZ(p.Position);haveHolder=true;}
            }
            if(!alive)return;
            front=threat==self.Id || !haveHolder && role==Role.Catch;
            separate=true;
            var north=new Vector2(0,-1);
            if(!ArenaMath.Inside(captain+north*5f,3f))north=-north;
            var dir=front?north:-north;
            float r=front?4.1f:Ranged(job)?7.25f:4.2f;
            if(front)
            {
                // Turn a fresh pull away from the group. With no established facing,
                // prefer the north side. Never spin to follow someone circling behind.
                var here=XZ(self.Position)-captain;
                if(bossCast==19696 && here.LengthSquared()>=2.25f)dir=Vector2.Normalize(here);
            }
            else if(haveHolder && Vector2.DistanceSquared(holder,captain)>1)
            {
                var away=Vector2.Normalize(captain-holder);
                if(bossCast==19696 || Vector2.Dot(dir,away)<.40f)dir=away;
            }
            else if(bossCast==19696)dir=-new Vector2(MathF.Sin(bossFace),MathF.Cos(bossFace));
            roleAnchor=captain+dir*r;
            if(!ArenaMath.Inside(roleAnchor,2.5f))
            {
                roleAnchor=captain+dir*2.5f;
                if(!ArenaMath.Inside(roleAnchor,2.5f)){separate=false;return;}
            }
            if(!front && bossCast==19696)Add(19696,captain,MathF.Atan2(-dir.X,-dir.Y),1f);
        }
        private float Cost(Vector2 from,Vector2 end,ReadOnlySpan<HazardPlayer> peers)
        {
            // Varis uses a 20-yalm square. Keep a three-yalm strip clear on each
            // side and avoid long corner paths. The five lane centres are +/-16.
            if(!ArenaMath.Inside(end,3f) || Vector2.DistanceSquared(end,Origin)>18f*18f)
                return float.PositiveInfinity;
            float travel=Vector2.Distance(from,end);
            float cost=travel*.68f + Vector2.Distance(Origin,end)*.24f;
            float border = MathF.Max(MathF.Abs(end.X-35), MathF.Abs(end.Y+683));
            cost+=MathF.Max(0,border-15f)*2f;
            if(BackToCenter) cost+=Vector2.Distance(Origin,end)*1.5f;
            if(aimKnown) cost+=MathF.Max(0,Vector2.Distance(end,aim)-aimDistance)*3.5f;
            if(separate)cost+=Vector2.Distance(end,roleAnchor)*2.45f;
            if(spread)
            {
                cost+=Vector2.Distance(end,roleAnchor)*(paired?4.8f:2f);
                foreach(ref readonly var peer in peers)
                    if(!peer.Dead)cost+=MathF.Max(0,8.5f-Vector2.Distance(end,XZ(peer.Position)))*7f;
            }
            // The four-line snapshot precedes the push by 2.6 seconds. Stay in the lane until it resolves.
            if(knock && (GapX==0 || counter))
            {
                var pushed=ArenaMath.Push(captain,end,PushDistance);
                if(!ArenaMath.Inside(pushed,3f))return float.PositiveInfinity;
                else cost+=Vector2.Distance(pushed,Origin)*.65f;
            }
            // Late hazards should guide the route without blocking a nearer snapshot.
            if(GapX!=0)cost+=MathF.Abs(end.X-GapX)*6f;
            for(int i=0;i<count;i++)
            {
                ref var w=ref shapes[i];
                float slack=w.Seconds-nearTime;
                bool later=slack>2.1f;
                if(w.Action==19670 && later)continue;
                var at=ArenaMath.At(from,end,w.Seconds);
                float danger=ArenaMath.Gap(w.Action,w.Source,w.Angle,at);
                float gap=at==end?danger:ArenaMath.Gap(w.Action,w.Source,w.Angle,end);
                if(danger<.55f)
                    cost+=(later?210f:3200f)+(later?30:90)*MathF.Min(20,.55f-danger);
                if(gap<.75f)cost+=(later?55f:130f)+MathF.Min(12,.75f-gap)*8;
                else cost+=MathF.Max(0,1.65f-gap)*2f;
            }
            if(lastGoal is {} previous && Vector2.DistanceSquared(previous,end)<.1f)cost-=1.25f;
            return cost;
        }
        internal Vector2? Plan(long now,HazardPlayer self,ReadOnlySpan<HazardPlayer> party,
            ReadOnlySpan<HazardActor> actors,Role role,uint job,ulong target)
        {
            if(now<lastTick || now-lastTick>1000)AfterHitch(now);
            var here=XZ(self.Position);
            bool outside=JustBeyondFence(here);
            if(self.Dead || !outside && !ArenaMath.Inside(here,0) || role is not (Role.Catch or Role.Damage))
            { Reset(); return null; }
            lastTick=now;
            Sample(now,actors,role,job,target);
            if(outside)
            {
                // Only the inward route may start beyond the fence. Re-evaluate
                // normal lanes and hazards as soon as we cross back inside it.
                BackToCenter=true;
                return lastGoal=Origin;
            }
            // 19679 resolves first. Both 6y stacks follow about eight seconds later.
            // Keep one safe X and divide it along Z. Preserve an established ordering.
            int lane=party.Length==1 && !party[0].Dead?stacks.Lanes(now,actors):0;
            paired=lane!=0;
            if(!paired)partnerSide=0;
            else
            {
                float dz=here.Y-party[0].Position.Z;
                if(partnerSide==0)partnerSide=MathF.Abs(dz)>1.75f?MathF.Sign(dz):role==Role.Catch?-1:1;
                GapX=lane;spread=true;
                roleAnchor=new(lane,Origin.Y+partnerSide*5f);
            }
            if(openingBoss!=0 && now<openingUntil && !paired && !spread && !knock && Lines==0 &&
                party.Length==1 && !party[0].Dead && party[0].Id!=self.Id && party[0].Id is not (0 or 0xE0000000))
            {
                // Two real stack markers. Leave the 10y disk on opposite sides
                // perpendicular to the line, and hold through the delayed hits.
                spread=paired=true;
                roleAnchor=Origin+openingAxis*(role==Role.Catch?12.5f:-12.5f);
            }
            float edge=Vector2.Distance(here,Origin);
            BackToCenter=edge>16.8f || BackToCenter && edge>10f;
            Formation(self,party,role,job);
            if(separate)
            {
                // Stop once clear of the boss. A moving target or minor facing change
                // must not repeatedly interrupt a casting player who is already safe.
                var h=here-captain;
                if(h.LengthSquared()>4 && h.LengthSquared()<=aimDistance*aimDistance &&
                   Vector2.Dot(Vector2.Normalize(h),Vector2.Normalize(roleAnchor-captain))>(front?.92f:.45f))
                    return lastGoal=null;
            }
            // Close on a selected enemy only when it is outside our weapon range.
            bool far=aimKnown&&Vector2.Distance(here,aim)>aimDistance+.4f;
            if(!separate && count==0 && !knock && !spread && !BackToCenter && !far) return lastGoal=null;
            float best=Cost(here,here,party);
            Vector2 dest=here;
            if(separate || paired)
            {
                float anchor=Cost(here,roleAnchor,party);
                if(anchor<best){dest=roleAnchor;best=anchor;}
            }
            if(lastGoal is {} old)
            {
                float sticky=Cost(here,old,party);
                if(sticky<best) { best=sticky;dest=old; }
            }
            // All five lane centers are represented. No candidate reaches the fence.
            for(int ix=-9;ix<=9;ix++)
            for(int iz=-9;iz<=9;iz++)
            {
                var q=Origin+new Vector2(ix*2,iz*2);
                float score=Cost(here,q,party);
                if(score<best) { best=score;dest=q; }
            }
            if(!float.IsFinite(best))return lastGoal=null;
            if(Vector2.DistanceSquared(dest,here)<.42f*.42f && ArenaMath.Inside(here,3f) &&
                (!knock || !counter && GapX!=0 || ArenaMath.Inside(ArenaMath.Push(captain,here,PushDistance),3f)))return lastGoal=null;
            return lastGoal=dest;
        }
    }

    // Late Loaded Gunshield only. The other two gunshields use the same four swords.
    internal sealed class StackWindow
    {
        private long last,start,linesAt;
        private ulong source,partner;
        private int lane;
        private bool charged,sent;
        internal void Reset()
        {
            last=start=linesAt=0;source=partner=0;lane=0;charged=sent=false;
        }
        internal void Boss(long now,ulong id,uint cast,float elapsed,float total)
        {
            if(source!=0 && (id!=source || now<last || now-last>1500 || now-start>31_000))Reset();
            if(id is 0 or 0xE0000000 || cast is 19671 or 19673){Reset();return;}
            last=now;
            if(cast!=19672)return;
            if(!(total is >=4.3f and <=5.3f && elapsed>=0 && elapsed<=total+.4f)){Reset();return;}
            long began=now-(long)(MathF.Min(elapsed,total)*1000);
            if(source==0 || Math.Abs(start-began)>650)
            {
                Reset();
                if(elapsed>total-1f)return;
                source=id;last=now;start=began;
            }
            else if(elapsed>=total-.6f)charged=true;
        }
        internal bool Burst(long now)=>charged && !sent && now-start is >=19_000 and <=23_800;
        internal void Mark(long now,ulong id,bool both)
        {
            if(Burst(now) && both && id is not (0 or 0xE0000000))partner=id;
        }
        internal bool Pending(long now)=>charged && !sent && partner!=0 && now-start is >=23_000 and <=28_000;
        internal static int North(Vector2 at,float yaw)
        {
            int i=(int)MathF.Round((at.X-19f)/8f);
            return i>=0 && i<5 && MathF.Abs(at.X-19f-8f*i)<.45f &&
                MathF.Abs(at.Y+707.6f)<.9f && MathF.Cos(yaw)>.9999f?i:-1;
        }
        // Telegraphed ghost swords do not count. Require four different real, aligned casts.
        internal int Lanes(long now,ReadOnlySpan<HazardActor> actors)
        {
            if(!charged || now-start is <22_700 or >30_500)return 0;
            if(linesAt!=0 && now-linesAt>5550)return 0;
            int columns=0,n=0;
            long earliest=long.MaxValue,latest=long.MinValue;
            Span<ulong> ids=stackalloc ulong[4];
            foreach(ref readonly var a in actors)
            {
                if(a.Action!=19636 || a.DataId!=11592 || a.NameId!=9360)continue;
                int i=North(new(a.Position.X,a.Position.Z),a.CastRotation??a.Rotation);
                if(i<0)continue;
                if(n==4 || (columns & 1<<i)!=0 || a.Id is 0 or 0xE0000000 || ids[..n].Contains(a.Id) ||
                   !(a.Total is >=4.3f and <=5.3f && a.Remaining>=0 && a.Remaining<=a.Total))return 0;
                long origin=now-(long)((a.Total-a.Remaining)*1000);
                if(origin-start is <22_700 or >25_000)return 0;
                earliest=Math.Min(earliest,origin);latest=Math.Max(latest,origin);
                ids[n++]=a.Id;columns|=1<<i;
            }
            if(n==4 && latest-earliest<=400)
            {
                int x=19+8*BitOperations.TrailingZeroCount((uint)(31^columns));
                if(linesAt==0){linesAt=earliest;lane=x;}
                if(x!=lane || Math.Abs(earliest-linesAt)>500)return 0;
                return lane;
            }
            // Hold the separation through the 0.3 s between sword and stack snapshots.
            // Never arm protection without four simultaneous casts.
            return linesAt!=0 && now-linesAt is >=4200 and <=5550?lane:0;
        }
        internal bool CanSend(long now,ulong id)=>Pending(now) && id==partner && linesAt!=0 &&
            now-linesAt is >=1700 and <=3450;
        internal void Sent()=>sent=true;
        internal static ulong Approved(Roster party,Roster present,ulong actor)
        {
            if(party.Count!=2 || actor==0 || party.Self!=actor || !party.HasLeader ||
               !party.SameParty(present) || present.Zone!=Territory || present.Leader!=party.Leader)return 0;
            return party.First==actor?party.Second:party.First;
        }
        // Two marked players cross-hit only within one 6y radius, not the sum of the radii.
        internal static bool Overlap(Vector3 self,Vector3 peer)
        {
            var a=new Vector2(self.X,self.Z);
            var b=new Vector2(peer.X,peer.Z);
            return float.IsFinite(self.Y) && float.IsFinite(peer.Y) && ArenaMath.Inside(a,0) &&
                ArenaMath.Inside(b,0) && Vector2.DistanceSquared(a,b)<=36f;
        }
        internal static uint Choose(bool protectedPeer,bool flashCooling,bool consumeBuff,bool shakeCooling) =>
            protectedPeer?0u:!flashCooling?16464u:!consumeBuff && !shakeCooling?7388u:0u;
    }

    // Projection only. This code has no queue, voting, exchange, inventory or game side effects.
    internal static class IdolBalance
    {
        internal static ReadOnlySpan<int> Prices => [3,5,3,5,3];
        // Need and Eligible use five 5-bit counts. The two high FarmTiming tags are optional.
        // Idols is this person's verified bag count. Keep is the required unspent balance.
        internal readonly record struct Member(ulong Self, int Need, int Eligible, int Held,
            int UsableHeld, int Idols, int Keep, bool Helper);
        internal readonly record struct Rounds(int Lower, int Median, int Upper);
        internal readonly record struct Estimate(int Players, int Missing, int HeldCredit,
            int Affordable, int Left, int Gap, int Cost, Rounds Roll, Rounds Balanced);

        private const int Mask=(1<<25)-1;
        private struct Row
        {
            internal ulong Self;
            internal int Eligible, Debt;
        }
        private static int Count(int data,int i) => (data>>(5*i))&31;

        internal static int Affordable(Member member,ReadOnlySpan<int> prices)
        {
            Span<Member> one=stackalloc Member[1];
            one[0]=member;
            return TryCurrent(one,prices,out var now) ? now.Affordable : -1;
        }

        internal static bool TryCurrent(ReadOnlySpan<Member> members,ReadOnlySpan<int> prices,out Estimate result)
        {
            Span<Row> rows=stackalloc Row[8];
            return Prepare(members,prices,rows,out result);
        }

        private static bool Prepare(ReadOnlySpan<Member> members,ReadOnlySpan<int> prices,
            Span<Row> rows,out Estimate result)
        {
            result=default;
            if (members.Length is <1 or >8 || prices.Length!=5) return false;
            Span<int> order=stackalloc int[5];
            for(int i=0;i<5;++i)
            {
                if (prices[i]<=0 || prices[i]>int.MaxValue/85) return false;
                int j=i;
                while(j>0 && prices[order[j-1]]>prices[i]) { order[j]=order[j-1];--j; }
                order[j]=i;
            }
            int n=0,missing=0,credit=0,buy=0;
            long cost=0,gap=0;
            Span<int> remaining=stackalloc int[5];
            for(int p=0;p<members.Length;++p)
            {
                var m=members[p];
                if(m.Self==0) return false;
                for(int j=0;j<p;++j) if(members[j].Self==m.Self) return false;
                if(m.Helper) continue;
                if(m.Idols<0 || m.Keep<0 || ((m.Held|m.UsableHeld)&~31)!=0 ||
                    (m.UsableHeld&~m.Held)!=0 || ((m.Need|m.Eligible)>>27)!=0) return false;
                int quota=0,price=0;
                for(int i=0;i<5;++i)
                {
                    int need=Count(m.Need,i),eligible=Count(m.Eligible,i);
                    if(need>17 || eligible>need)return false;
                    missing+=need;
                    if((m.UsableHeld&(1<<i))!=0)
                    {
                        if(eligible==0)return false;
                        --need;--eligible;++credit;
                    }
                    else if((m.Held&(1<<i))!=0) eligible=0; // unique local box blocks new ones
                    remaining[i]=need;
                    price+=prices[i]*need;
                    quota|=eligible<<(5*i);
                }
                // Only the current display spends this hypothetical budget. Future drops
                // may cover a different part, so the simulations defer buying to the end.
                int budget=Math.Max(0,m.Idols-m.Keep);
                foreach(int i in order)
                {
                    int take=Math.Min(remaining[i],budget/prices[i]);
                    buy+=take;
                    budget-=take*prices[i];
                }
                long debt=Math.Max(0L,(long)price+m.Keep-m.Idols);
                cost+=price;gap+=debt;
                if(cost>int.MaxValue || gap>int.MaxValue)return false;
                int at=n++;
                while(at>0 && rows[at-1].Self>m.Self){rows[at]=rows[at-1];--at;}
                rows[at]=new Row { Self=m.Self,Eligible=quota,Debt=(int)debt };
            }
            result=new(n,missing,credit,buy,missing-credit-buy,(int)gap,(int)cost,default,default);
            return true;
        }

        // The input order, including duplicates, is preserved. Use gained=0 when this
        // round's idols were already counted. A zero result for a slot is no recommendation.
        internal static bool TryAssign(ReadOnlySpan<Member> members,ReadOnlySpan<int> prices,
            ReadOnlySpan<uint> drops,Span<ulong> winners,int gained=2)
        {
            if(drops.Length is <1 or >3 || winners.Length<drops.Length)return false;
            winners[..drops.Length].Clear();
            Span<Row> rows=stackalloc Row[8];
            if(gained<0 || !Prepare(members,prices,rows,out var now))return false;
            rows=rows[..now.Players];
            int parts=0;
            for(int i=0;i<drops.Length;++i)
            {
                if(drops[i] is <30137 or >30141)return false;
                parts|=(int)(drops[i]-30137)<<(3*i);
            }
            Gain(rows,gained);
            int awarded=Assign(rows,Draw.Create(parts,drops.Length,prices));
            for(int i=0;i<drops.Length;++i)
            {
                int p=CountWinner(awarded,i);
                if(p>=0)winners[i]=rows[p].Self;
            }
            return true;
        }

        private readonly record struct Draw(int Parts,int N,int Valid,int A,int B,int C)
        {
            internal int Part(int index) => (Parts>>(3*index))&7;
            internal int Price(int subset) => ((subset&1)==0?0:A)+((subset&2)==0?0:B)+((subset&4)==0?0:C);
            internal static Draw Create(int parts,int n,ReadOnlySpan<int> prices)
            {
                int x=parts&7,y=(parts>>3)&7,z=(parts>>6)&7;
                int valid=(1<<(1<<n))-1;
                // A person may receive a part only once per run, even on repeated drops.
                if(x==y)valid&=~((1<<3)|(1<<7));
                if(x==z)valid&=~((1<<5)|(1<<7));
                if(y==z)valid&=~((1<<6)|(1<<7));
                return new(parts,n,valid,prices[x],prices[y],prices[z]);
            }
        }

        private static int CountWinner(int awarded,int i) => ((awarded>>(4*i))&15)-1;
        private static void Gain(Span<Row> rows,int amount)
        {
            foreach(ref var r in rows)r.Debt=Math.Max(0,r.Debt-amount);
        }

        // Exact three-drop subset DP. A candidate improves the sum of squared personal
        // shortfalls by debt^2 - remaining^2. Equal scores prefer more total relief,
        // fewer assignments, then stable sorted character IDs. No pooled balances.
        private readonly record struct Score(long Saving,int Relief,int Used,int Award)
        {
            internal bool Beats(Score other) =>
                Saving!=other.Saving ? Saving>other.Saving :
                Relief!=other.Relief ? Relief>other.Relief :
                Used!=other.Used ? Used<other.Used : Award<other.Award;
        }
        private static int Assign(ReadOnlySpan<Row> rows,Draw d)
        {
            Span<Score> dp=stackalloc Score[8];
            dp.Fill(new Score(-1,0,0,0));
            dp[0]=default;
            int last=(1<<d.N)-1;
            for(int p=0;p<rows.Length;++p)
            {
                int debt=rows[p].Debt;
                if(debt==0 || rows[p].Eligible==0)continue;
                int can=0;
                for(int i=0;i<d.N;++i)if(Count(rows[p].Eligible,d.Part(i))>0)can|=1<<i;
                if(can==0)continue;
                for(int mask=last;mask>0;--mask)
                {
                    int selected=can&mask;
                    for(int sub=selected;sub>0;sub=(sub-1)&selected)
                    {
                        if((d.Valid&(1<<sub))==0)continue;
                        var prior=dp[mask^sub];
                        if(prior.Saving<0)continue;
                        int paid=Math.Min(debt,d.Price(sub));
                        int packed=(sub&1)|((sub&2)<<3)|((sub&4)<<6);
                        var candidate=new Score(prior.Saving+paid*(2L*debt-paid),
                            prior.Relief+paid,prior.Used+System.Numerics.BitOperations.PopCount((uint)sub),
                            prior.Award | packed*(p+1));
                        if(candidate.Beats(dp[mask]))dp[mask]=candidate;
                    }
                }
            }
            Score best=default;
            for(int mask=1;mask<=last;++mask)if(dp[mask].Beats(best))best=dp[mask];
            return best.Award;
        }

        private static void Award(ref Row r,int part,int price)
        {
            r.Eligible-=1<<(part*5);
            r.Debt=Math.Max(0,r.Debt-price);
        }
        private static void Advance(Span<Row> rows,Draw d,Random? roll)
        {
            Gain(rows,2);
            int assigned=roll==null?Assign(rows,d):0;
            for(int i=0;i<d.N;++i)
            {
                int part=d.Part(i),winner=-1;
                if(roll==null)winner=CountWinner(assigned,i);
                else
                {
                    // All currently eligible players may roll, including someone whose
                    // remaining equipment could already be paid for with idols.
                    int count=0;
                    for(int p=0;p<rows.Length;++p)
                    {
                        if(Count(rows[p].Eligible,part)==0)continue;
                        bool duplicate=false;
                        for(int j=0;j<i;++j)
                            if(d.Part(j)==part && CountWinner(assigned,j)==p)duplicate=true;
                        if(!duplicate && roll.Next(++count)==0)winner=p;
                    }
                    assigned|=(winner+1)<<(4*i);
                }
                if(winner>=0)Award(ref rows[winner],part,d.Price(1<<i));
            }
        }
        private static int Finish(ReadOnlySpan<Row> rows,int round)
        {
            int max=0;
            foreach(var r in rows)
            {
                if(r.Debt>0 && r.Eligible!=0)return -1;
                max=Math.Max(max,r.Debt);
            }
            // If no remaining recipient can take a useful drop, all future turns
            // are deterministic. Skip them without dropping the personal reserves.
            return round+max/2+max%2;
        }
        private static Rounds Quantiles(Span<int> samples)
        {
            samples.Sort();
            return new(samples[19],samples[96],samples[172]);
        }

        // Simulate paired drop sequences for current random rolls and the per-round
        // balanced recommendation. History contains actual 5x5-bit DropCounts, not
        // independent part percentages. Call on a changed snapshot only, never per frame.
        internal static bool TryEstimate(ReadOnlySpan<Member> members,ReadOnlySpan<int> prices,
            ReadOnlySpan<int> history,out Estimate result)
        {
            result=default;
            Span<Row> initial=stackalloc Row[8];
            if(history.Length>12 || !Prepare(members,prices,initial,out var now))return false;
            initial=initial[..now.Players];
            Span<Draw> draws=stackalloc Draw[22];
            int size=0;
            for(int a=0;a<3;++a)
                for(int b=a+1;b<4;++b)
                    for(int c=b+1;c<5;++c)
                        draws[size++]=Draw.Create(a|(b<<3)|(c<<6),3,prices);
            foreach(int observed in history)
            {
                if(observed<=0 || (observed&~Mask)!=0)return false;
                int parts=0,n=0;
                for(int i=0;i<5;++i)
                {
                    int copies=Count(observed,i);
                    if(n+copies>3)return false;
                    for(int j=0;j<copies;++j)parts|=i<<(3*n++);
                }
                draws[size++]=Draw.Create(parts,n,prices);
            }
            int done=Finish(initial,0);
            if(done>=0)
            {
                Rounds both=new(done,done,done);
                result=now with { Roll=both,Balanced=both };
                return true;
            }

            Span<Row> random=stackalloc Row[8], balanced=stackalloc Row[8];
            random=random[..initial.Length];
            balanced=balanced[..initial.Length];
            Span<int> aTimes=stackalloc int[192],bTimes=stackalloc int[192];
            var dropRng=new Random(725);
            var rollRng=new Random(30227);
            for(int sample=0;sample<aTimes.Length;++sample)
            {
                initial.CopyTo(random);
                initial.CopyTo(balanced);
                int a=-1,b=-1,round=0;
                while(a<0 || b<0)
                {
                    ++round;
                    var d=draws[dropRng.Next(size)];
                    if(a<0)
                    {
                        Advance(random,d,rollRng);
                        a=Finish(random,round);
                    }
                    if(b<0)
                    {
                        Advance(balanced,d,null);
                        b=Finish(balanced,round);
                    }
                }
                aTimes[sample]=a;
                bTimes[sample]=b;
            }
            result=now with { Roll=Quantiles(aTimes),Balanced=Quantiles(bTimes) };
            return true;
        }
    }

    // One roster and one new native log cursor per round. The adapter only delivers
    // validated /p rows, in order, with the local monotonic time of observation.
    internal sealed class PartyWords
    {
        internal const string Legend="集 连刷 · 试 单次 · 准 输出 · 接 接刀 · 助 输出协助 · 守 接刀协助\n行 报名 · 应 确认参加 · 定 收齐参加回复 · 复 复核参加 · 协 仅协助本轮 · 票 现在可报名 · 齐 不用再刷 · 妥 目标已核对 · 兑 本人选择兑换 · 缓 停止、确认不全或不兑换\n开 可以开箱 · 收 核对分配 · 核 分配已核对 · 退 退出 · 停 本轮后停 · 限 达到上限\n回 已出本 · 留 出本保箱 · 止 出本已达上限 · 验 收齐出本回复 · 合 确认可以开箱或收尾 · 启 兑换前仍在场";
        internal const string Letters="集试准接助守行齐开收停应退限定核回留止验妥缓复合协票兑启";
        internal static bool Candidate(string? line)=>line is {Length:1} && Letters.Contains(line[0]);
        internal readonly Roster Party;
        internal readonly ulong[] Ids;
        internal readonly Mode Mode;
        internal enum Plan { Wait, Queue, End, Halt }
        internal readonly Dictionary<ulong,string> Ready=new();
        private const int EchoMs=9_000, AskMs=90_000, ReminderMs=18_000, EarlyMs=30_000, PhaseMs=300_000;
        private readonly HashSet<ulong> standing=new(),received=new(),confirmed=new(),capped=new();
        private const int ConfirmMs=12_000;
        // Allow a participant to signal a missing echo or an incomplete group
        // before registration or use. Safety also requires its own local proof.
        internal const int QuietMs=3_200;
        private long firstRelease,lastRelease;
        // Allow a brief loading screen to end and a missing-echo veto to arrive.
        // Overlap the wait with collection, while still covering the last sender.
        internal bool ReadyToRelease(long now)=>Released && firstRelease>0 &&
            now-firstRelease>=7500 && now-lastRelease>=6800;
        internal bool Missing(string key,long now)
        {
            if(!requests.TryGetValue(key,out var sent))return false;
            // Let the leader veto a shared loss first. The other clients still
            // retain their own veto if the loss affects only one recipient.
            if(key=="合")return now-sent.At>=3500 || now-Math.Max(lastRelease,sent.At)>=(Party.IsLeader?1500:2050);
            return now-sent.At>=2000;
        }
        private bool Concluding=>requests.ContainsKey("妥") || requests.ContainsKey("兑");
        internal bool AwaitingRelease=>Concluding || requests.ContainsKey("验");
        internal bool ReleaseExpired(long now)=>requests.TryGetValue("合",out var sent) && now-sent.At>ConfirmMs;
        private readonly HashSet<ulong> committed=new(),checkedLoot=new(),verifiedOutside=new();
        private readonly HashSet<ulong> joiningNow=new(),released=new();
        private readonly Dictionary<ulong,string> returns=new(),conclusions=new();
        private long checkedAt,readySince;
        // "复/协" declares demand; after the existing veto interval a separate
        // short-lived report confirms that the client can still enter now.
        private readonly HashSet<ulong> atQueue=new();
        private long firstTicket,lastTicket,orderSentAt;
        internal bool SentTicket=>requests.ContainsKey("票");
        internal bool TicketTime(long now)=>CheckIn && checkedAt>0 && now-checkedAt>=QuietMs;
        private const long TicketWindow=1800, TicketDeadline=9_600, RecallWindow=2_250;
        internal bool Answered=>confirmed.Contains(Party.Self);
        internal bool Joining=>requests.ContainsKey("定");
        private bool vetoed;
        internal bool CanWithdraw=>!vetoed && !requests.ContainsKey("缓") &&
            (Ending && Concluding ||
             instance!=0 && !inside && (won==0 && (requests.ContainsKey("行") || requests.ContainsKey("应")) ||
                CanLeave && (requests.ContainsKey("回") || requests.ContainsKey("止"))));
        private bool AllAnswered=>confirmed.Count==Ids.Length-1;
        internal bool Determined=>AllAnswered && committed.Count==Ids.Length-1;
        internal string Confirmation {get;private set;}="复";
        // Only downgrade a previously declared need. A follower uses the same
        // final reply slot. A request already sent must instead be vetoed.
        internal bool WithdrawDemand()
        {
            if(Mode!=Mode.Farm || instance==0 || won!=0 || mine is not ("准" or "接") ||
               requests.ContainsKey("复"))return false;
            if(Party.IsLeader)Ready[Party.Self]=mine=="接"?"守":"助";
            else Confirmation="协";
            return true;
        }
        internal bool CheckIn=>Determined && (Party.IsLeader?joiningNow.Count==Ids.Length-1:joiningNow.Contains(Party.Self));
        internal bool Released=>released.Count==Ids.Length;
        internal bool CanRegister(long now)
        {
            if(!Advance(now) || !Party.IsLeader || !CheckIn || checkedAt==0 || instance==0)return false;
            if(now-commit>ConfirmMs || now-checkedAt>EchoMs){Fail("本轮参加确认已过期，未报名");return false;}
            if(Mode==Mode.Farm && !Ready.Values.Any(s=>s is "准" or "接"))
            {Fail("本轮已无刷取需求，未报名，请重新核对库存");return false;}
            // Do not let a delayed self echo or a delayed batch reset the clock.
            // The first outgoing order, not the first incoming reply, starts it.
            bool all=atQueue.Count==Ids.Length-1;
            long at=all?lastTicket:now;
            if(orderSentAt<=0 || at-orderSentAt>TicketDeadline ||
               at-checkedAt>QuietMs+TicketWindow || firstTicket>0 && at-firstTicket>TicketWindow)
            {Fail("队员就绪已过期，未报名");return false;}
            // A peer may stop just after sending its last reply. Give it a
            // complete chat cooldown and let the leader read the withdrawal.
            return TicketTime(now) && all && now-lastTicket>=RecallWindow;
        }
        internal bool CheckedLoot=>Party.IsLeader?checkedLoot.Count==Ids.Length-1:checkedLoot.Contains(Party.Self);
        internal bool EndEcho=>conclusions.ContainsKey(Party.Self);
        internal bool EndConfirmed=>conclusions.Count==Ids.Length;
        internal bool EndDeferred=>conclusions.ContainsValue("缓");
        // A payer can only declare its own intent. A departure witness says
        // nothing about what the sender may spend, even for its own character.
        private readonly HashSet<ulong> witnessed=new();
        private long firstWitness,lastWitness;
        internal bool HasPayers=>Ending && conclusions.ContainsValue("兑");
        internal bool MyOffer=>Ending && conclusions.GetValueOrDefault(Party.Self)=="兑";
        private bool PayersPresent=>HasPayers && conclusions.All(p=>p.Value!="兑" || witnessed.Contains(p.Key));
        internal bool Witnessed=>witnessed.Count==Ids.Length;
        internal bool WitnessSent=>requests.ContainsKey("启");
        internal bool DepartureWindow(long now)=>Witnessed && !Failed && firstWitness>0 &&
            now-lastWitness>=6800 && now-firstWitness<=15_000;
        internal bool DepartureExpired(long now)=>now-lastRelease>85_000 ||
            firstWitness>0 && now-firstWitness>15_000 ||
            !Witnessed && (firstWitness>0 && now-firstWitness>4000 ||
                requests.TryGetValue("启",out var sent) && now-sent.At>4000);
        internal bool Returned=>returns.ContainsKey(Party.Self);
        internal int OutsideCount=>returns.Count;
        internal string ReturnLabel(ulong id)=>returns.GetValueOrDefault(id) switch
        {
            "留"=>"已出本 · 保留箱子",
            "止"=>"已出本 · 达到上限",
            "回"=>verifiedOutside.Contains(id)?"出本已核对":"已出本",
            _=>"等待出本确认"
        };
        internal bool AllOutside=>returns.Count==Ids.Length;
        internal bool OutsideEcho=>verifiedOutside.Contains(Party.Self);
        internal bool OutsideReady=>AllOutside && verifiedOutside.Count==Ids.Length;
        private bool Ending=>verdict=="齐" && instance==0;
        internal bool CanLeave{get;private set;}
        internal bool AtCap=>capped.Count!=0;
        internal bool CapEcho=>capped.Contains(Party.Self);
        internal long RepeatAt=ReminderMs;
        private readonly Dictionary<ulong,long> early=new();
        private readonly Dictionary<string,(long At,int Attempts,bool Pending)> requests=new();
        private long clock,asked,instance,won,commit,report,opened,combatEnd;
        private bool final,reminder,repeatDue,sampled,inside,combat,realChest;
        private string mine="",verdict="",waitingVerdict="";
        internal bool Requested=>asked!=0;
        internal bool Last {get;private set;}
        internal int Opening=>standing.Count;
        internal int Receipts=>received.Count;
        internal bool Open=>!Failed && won>0 && (standing.Count==Ids.Length || !Party.IsLeader && realChest);
        // Only the leader may interact with a chest, and only after all snapshots.
        // A follower with its own echo can also see an actual rollable coffer
        // even if some earlier party lines were lost. This proves no allocation.
        internal void ObserveChest(long now)
        {
            if(!Advance(now) || Party.IsLeader || !Settling || !Present(Party.Self))return;
            realChest=true;
            if(opened==0)opened=now;
        }
        internal bool Collected=>Open && received.Count==Ids.Length;
        internal bool Present(ulong id)=>standing.Contains(id);
        internal bool Reported(ulong id)=>received.Contains(id);
        internal string Error{get;private set;}="";
        internal bool Failed=>Error.Length!=0;
        internal bool Matches(Roster party)=>party.HasLeader && party.Leader==Party.Leader &&
            party.Self==Party.Self && party.SameParty(Party);
        internal PartyWords(Roster party,Mode mode,long now)
        {
            if(!party.HasLeader || now<=0 || mode is not (Mode.Farm or Mode.Once))throw new ArgumentException();
            Party=party;Mode=mode;clock=now;
            Ids=Enumerable.Range(0,party.Count).Select(i=>party[i]).OrderBy(x=>x).ToArray();
        }
        internal string Ask=>Mode==Mode.Once?"试":"集";
        internal static string Reply(Role role,bool needs)=>
            role==Role.Catch?(needs?"接":"守"):role==Role.Damage?(needs?"准":"助"):"";
        internal string Expected=>mine;
        private void Fail(string text){if(!Failed)Error=text;}
        private bool Participant(ulong id)=>asked!=0 && (id==Party.Leader || Ready.ContainsKey(id) || Present(id));
        private bool Pending(string word)=>requests.TryGetValue(word,out var request) && request.Pending;
        private bool Settling=>won!=0 && (!sampled || inside && !combat);

        private bool Advance(long now)
        {
            if(Failed || now<clock)return false;
            clock=now;
            if(asked==0 && readySince!=0 && !Party.IsLeader && now-readySince>AskMs)
                Fail("未收到队长召集，请核对队伍后重新开始");
            if(commit==0 && asked!=0 && now-asked>AskMs)Fail("等待小队准备超时");
            if(commit!=0 && !final && now-commit>EchoMs)Fail("本轮准备结果已过期");
            if(instance!=0 && !CheckIn && won==0 && now-commit>ConfirmMs)Fail("未收齐本轮参加确认，未报名");
            if(Ending && !EndConfirmed && now-commit>30_000)Fail("收尾确认不全，未兑换");
            if(won!=0 && opened==0 && now-won>PhaseMs)Fail("等待全队开箱超时");
            if(opened!=0 && !Collected && now-opened>PhaseMs)Fail("等待全队分配超时");
            foreach(var pair in requests)
            {
                var request=pair.Value;
                if(!request.Pending || request.Attempts<2 || now-request.At<=EchoMs)continue;
                // A reminder only repeats an already witnessed fact. A missing
                // repeat echo cannot erase the first echo or delay a valid verdict.
                if(pair.Key==Ask && asked!=0 || pair.Key==mine && Ready.ContainsKey(Party.Self) ||
                    pair.Key=="停" && Last)continue;
                Fail("小队频道没有回显，已停刷");
                break;
            }
            return !Failed;
        }
        private bool Available(string word,long now)
        {
            if(word=="停")return Participant(Party.Self) && !Last && verdict!="齐";
            if(word=="票")return instance!=0 && !Party.IsLeader && !inside && won==0 &&
                TicketTime(now) && now-commit<=ConfirmMs && !SentTicket;
            if(word=="应")return instance!=0 && !Party.IsLeader && won==0 && !Answered;
            if(word=="定")return instance!=0 && !Party.IsLeader && won==0 && AllAnswered && !committed.Contains(Party.Self);
            if(word==Confirmation)return instance!=0 && !Party.IsLeader && won==0 && Determined && !CheckIn;
            if(word=="合")return !inside && !released.Contains(Party.Self) &&
                (final && Ending && EndConfirmed && !EndDeferred || CanLeave && OutsideReady && !Last);
            if(word=="缓")return final && Ending && !Released ||
                instance!=0 && !inside && (won==0 && Joining && !CheckIn || CanLeave && !Released);
            if(word is "妥" or "兑")return final && Ending && !EndEcho;
            if(word=="启")return final && Ending && EndConfirmed && !EndDeferred && HasPayers &&
                ReadyToRelease(now) && !WitnessSent && (MyOffer || PayersPresent);
            if(word=="核")return !Party.IsLeader && Settling && Collected && !CheckedLoot;
            if(word=="退")return Party.IsLeader && Settling && Collected && CheckedLoot && !CanLeave;
            if(word is "回" or "留" or "止")return Mode==Mode.Farm && !inside && CanLeave && Collected && !Returned;
            if(word=="验")return Mode==Mode.Farm && !inside && CanLeave && AllOutside && !OutsideEcho;
            if(word=="限")return Mode==Mode.Farm && Settling && !CapEcho;
            if(word=="开")return Settling && !Present(Party.Self);
            if(word=="收")return Settling && Open && report>0 && !Reported(Party.Self);
            if(instance!=0 || commit!=0 || mine.Length==0 || Pending("停"))return false;
            if(Party.IsLeader)
                return word==Ask && (asked==0 || Ready.Count<Ids.Length && now-asked>=RepeatAt) ||
                    word is "行" or "齐" && word==Outcome(now);
            return asked>0 && word==mine && (!Ready.ContainsKey(Party.Self) || repeatDue);
        }
        internal bool CanSend(string word,long now)
        {
            if(!Candidate(word) || !Advance(now) || !Available(word,now))return false;
            if(!requests.TryGetValue(word,out var old))return true;
            // Leave no overlap between the two self-echo windows.
            return old.Attempts<2 && now-old.At>=7_500 && (!old.Pending || now-old.At>EchoMs);
        }
        internal bool Reserve(string word,long now)
        {
            if(!CanSend(word,now))return false;
            requests.TryGetValue(word,out var old);
            requests[word]=(now,old.Attempts+1,true);
            if(word=="行" && orderSentAt==0)orderSentAt=now;
            if(word==mine){repeatDue=false;waitingVerdict="";}
            return true;
        }
        internal void SetReady(Role role,bool needs)
        {
            if(Failed || final)return;
            var reply=Reply(role,Mode==Mode.Once || needs);
            if(reply=="" || mine!="" && mine!=reply){Fail("分工或目标有变化，请重新启动");return;}
            mine=reply;
            if(readySince==0)readySince=clock;
            if(Party.IsLeader)Ready[Party.Self]=reply;
        }

        // Call before reading each batch. An early "开" can race the local duty
        // event only during the brief post-combat interval. It never opens a box.
        internal void ObserveDuty(bool inDuty,bool inCombat,long now)
        {
            if(!Advance(now))return;
            if(!inDuty || inCombat)
            {
                combatEnd=0;early.Clear();
            }
            else if(instance!=0 && inside && combat && won==0)combatEnd=now;
            sampled=true;inside=inDuty;combat=inCombat;
        }
        private void Standing(ulong sender,long now)
        {
            if(standing.Add(sender) && standing.Count==Ids.Length)opened=now;
        }
        private void Verdict(string line,long now)
        {
            if(line=="齐" && (Mode==Mode.Once || mine is "准" or "接"))
            {Fail("本人仍需刷取，请核对队伍");return;}
            verdict=line;commit=now;
        }

        internal void Receive(ulong sender,string line,long now)
        {
            if(!Candidate(line) || !Party.Contains(sender) || !Advance(now))return;
            bool self=Party.Self==sender;
            if(self)
            {
                if((line is "开" or "收") && !Settling)return;
                if(!requests.TryGetValue(line,out var sent) || !sent.Pending ||
                    now<sent.At || now-sent.At>EchoMs)return;
                requests[line]=(sent.At,sent.Attempts,false);
            }
            if(line=="停")
            {
                if(!Participant(sender) || verdict=="齐")return;
                Last=true;
                if(instance==0)Fail("队员已停刷，取消报名");
                return;
            }
            // A participant can miss one reply and be unable to veto while loading.
            // A fresh positive reply requires seeing the entire preceding round.
            if(line=="票")
            {
                if(Party.IsLeader && sender!=Party.Leader && instance>0 && !inside && won==0 &&
                    CheckIn && joiningNow.Contains(sender) && now-checkedAt>=QuietMs-800 &&
                    now-commit<=ConfirmMs && atQueue.Add(sender))
                {
                    if(firstTicket==0)firstTicket=now;
                    lastTicket=now;
                }
                return;
            }
            if(line is "应" or "定" or "复" or "协")
            {
                if(won!=0 || sender==Party.Leader || Party.IsLeader && !Ready.ContainsKey(sender) ||
                    !(instance>0 || verdict=="行" || Party.IsLeader && Pending("行")))return;
                if(line=="应")confirmed.Add(sender);
                else if(line=="定" && confirmed.Contains(sender))committed.Add(sender);
                else if(line is "复" or "协" && committed.Contains(sender))
                {
                    if(line=="协")
                    {
                        if(Mode!=Mode.Farm || !Ready.TryGetValue(sender,out var role) ||
                           role is not ("准" or "接"))return;
                        if(joiningNow.Contains(sender)){Fail("参加确认后需求变化，未报名");return;}
                        Ready[sender]=role=="接"?"守":"助";
                    }
                    if(joiningNow.Add(sender) && CheckIn)checkedAt=now;
                }
                return;
            }
            if(line=="合")
            {
                if((Ending && conclusions.GetValueOrDefault(sender) is ("妥" or "兑") ||
                    CanLeave && verifiedOutside.Contains(sender)) && released.Add(sender))
                {
                    if(firstRelease==0)firstRelease=now;
                    lastRelease=now;
                }
                return;
            }
            if(line=="启")
            {
                if(!HasPayers || EndDeferred || !Ending || witnessed.Contains(sender))return;
                if(!Released || now-lastRelease<5000 ||
                    conclusions.GetValueOrDefault(sender)!="兑" && !PayersPresent)
                {Fail("兑换确认顺序异常，未出发");return;}
                witnessed.Add(sender);
                if(firstWitness==0)firstWitness=now;
                lastWitness=now;
                return;
            }
            if(line is "妥" or "兑" or "缓")
            {
                if(line=="缓" && instance!=0)
                {
                    vetoed=true;
                    if(won==0 && !inside)Fail("队员已停止或未确认参加，已取消报名");
                    else if(CanLeave)Fail("队员已停止或未收齐出本回复，已保留装备箱");
                    return;
                }
                if(Ending || Party.IsLeader && Pending("齐"))
                {
                    if(line=="缓")vetoed=true;
                    if(conclusions.TryGetValue(sender,out string? prior) && prior!=line)
                    {Fail("收尾意向有变化，未兑换");return;}
                    conclusions[sender]=line;
                }
                return;
            }
            if(instance!=0)
            {
                if(line=="核" && sender!=Party.Leader && Settling && Collected)
                {checkedLoot.Add(sender);return;}
                if(line=="退" && sender==Party.Leader && Settling && Collected && CheckedLoot)
                {CanLeave=true;return;}
                // Participants can be in different zones. Read peer returns even while
                // waiting for our own leave callback, never before an approved departure.
                if(line is "回" or "留" or "止" or "验")
                {
                    if(Mode!=Mode.Farm || !CanLeave || !Collected)return;
                    if(line=="验")
                    {
                        if(returns.ContainsKey(sender))verifiedOutside.Add(sender);
                        return;
                    }
                    if(returns.TryGetValue(sender,out string? prior) && prior!=line)
                    {Fail("出本意向发生变化，已保留装备箱");return;}
                    returns[sender]=line;
                    if(line=="留")Last=true;
                    if(line=="止")capped.Add(sender);
                    return;
                }
                if(line=="限" && inside && Mode==Mode.Farm){capped.Add(sender);return;}
                if(line=="开")
                {
                    if(Settling)Standing(sender,now);
                    else if(!self && won==0 && inside && !combat && combatEnd!=0 && now-combatEnd<=EarlyMs)
                        early.TryAdd(sender,now);
                }
                else if(line=="收" && Settling && Open)received.Add(sender);
                return;
            }
            if(commit!=0 || Pending("停"))return;
            if(line is "集" or "试")
            {
                if(sender!=Party.Leader)return;
                if(line!=Ask){Fail("队长选择的刷取方式不同");return;}
                if(asked==0){asked=now;return;}
                // The original call establishes the window. An actual second ask
                // permits at most one repeat by a follower whose first echo arrived.
                if(!self && !reminder && now-asked>=7_500)
                {
                    reminder=true;
                    repeatDue=Ready.ContainsKey(Party.Self);
                }
                return;
            }
            if(asked==0)return;
            if(line is "准" or "接" or "助" or "守")
            {
                if(sender==Party.Leader || self && line!=mine ||
                    Mode==Mode.Once && line is "助" or "守")return;
                if(Ready.TryGetValue(sender,out string? old) && old!=line)
                {Fail("同一队员发出了不同的准备口令");return;}
                Ready[sender]=line;
                if(self && waitingVerdict!="")Verdict(waitingVerdict,now);
                return;
            }
            if(line is not ("行" or "齐") || sender!=Party.Leader || mine=="")return;
            if(self && Outcome(now)!=line){Fail("准备结果有变化");return;}
            if(!Ready.ContainsKey(Party.Self))
            {
                // A leader can see our reply before our own log catches up.
                // Only the matching, already-reserved local echo may unlock it.
                if(!self && requests.TryGetValue(mine,out var reply) && reply.Pending &&
                    now-reply.At<=EchoMs)
                {
                    if(waitingVerdict!="" && waitingVerdict!=line)Fail("队长的准备结果有变化");
                    else waitingVerdict=line;
                }
                return;
            }
            Verdict(line,now);
        }
        internal string Outcome(long now)
        {
            if(!Party.IsLeader || Failed || asked==0 || now<clock || now-asked>AskMs ||
                Ready.Count!=Ids.Length || commit!=0 || Pending("停"))return "";
            if(Mode==Mode.Farm && !Ready.Values.Any(s=>s is "准" or "接"))return "齐";
            if(Ready.Values.Count(s=>s is "接" or "守")!=1){Fail("全队只选一人接刀");return "";}
            return "行";
        }
        internal Plan Resolve(long now)
        {
            if(!Advance(now))return Failed?Plan.Halt:Plan.Wait;
            if(final && Ending)return Plan.End;
            if(commit==0 || final || Pending("停"))return Plan.Wait;
            final=true;
            if(verdict=="齐")return Plan.End;
            instance=now;return Plan.Queue;
        }
        internal void Victory(long now)
        {
            if(!Advance(now) || instance<=0 || won!=0){Fail("本轮通关顺序有误");return;}
            won=now;
            if(inside && !combat && combatEnd!=0 && now-combatEnd<=EarlyMs)
                foreach(var row in early)
                    if(now-row.Value<=EarlyMs)Standing(row.Key,now);
            early.Clear();
        }
        internal void Verified(long now)
        {
            if(Advance(now) && Settling && Open && report==0)report=now;
        }
    }

    // One line per player. The caller binds the native Party sender and current victory
    // before collecting reports. Omitted items never count as a pass.
    internal readonly record struct PartyReceipt(int Dropped, int Gained, int Passed)
    {
        private const string Parts = "头身手腿脚";
        private bool Valid => Dropped is > 0 and <= 31 && BitOperations.PopCount((uint)Dropped) <= 3 &&
            ((Gained | Passed) & ~Dropped) == 0 && (Gained & Passed) == 0;

        internal string Text
        {
            get
            {
                if (!Valid) return "";
                Span<char> line = stackalloc char[6];
                int n = 0;
                for (int kind = 0; kind < 3; kind++)
                {
                    int mask = kind == 0 ? Gained : kind == 1 ? Passed : Dropped & ~(Gained | Passed);
                    if (kind != 0 && mask == 0) continue;
                    line[n++] = "收弃余"[kind];
                    for (int i = 0; i < Parts.Length; i++)
                        if ((mask & (1 << i)) != 0) line[n++] = Parts[i];
                }
                return new string(line[..n]);
            }
        }

        internal static bool Candidate(string? text) => TryParse(text, out _);

        internal static bool TryParse(string? text, out PartyReceipt receipt)
        {
            receipt = default;
            if (text == null || text.Length is < 2 or > 6 || text[0] != '收') return false;
            int all = 0, won = 0, pass = 0, kind = 0, last = 0;
            for (int i = 1; i < text.Length; i++)
            {
                char c = text[i];
                if (c is '弃' or '余')
                {
                    int next = c == '弃' ? 1 : 2;
                    if (next <= kind || kind != 0 && last == 0) return false;
                    kind = next;
                    last = 0;
                    continue;
                }
                int index = Parts.IndexOf(c);
                if (index < 0) return false;
                int bit = 1 << index;
                if (bit <= last || (all & bit) != 0) return false;
                all |= bit;
                last = bit;
                if (kind == 0) won |= bit;
                if (kind == 1) pass |= bit;
            }
            var result = new PartyReceipt(all, won, pass);
            if (last == 0 || !result.Valid) return false;
            receipt = result;
            return true;
        }

        internal static bool Agreed(Roster party, PartyReceipt mine,
            IReadOnlyDictionary<ulong, PartyReceipt> reports, out int noDemand, out string why)
        {
            noDemand = 0;
            why = "等待全队核对装备箱";
            if (!party.HasLeader || !mine.Valid || reports == null || reports.Count > party.Count)
                return false;
            int won = mine.Gained, allPassed = mine.Passed, checkedIds = 0;
            foreach (var pair in reports)
            {
                if (!party.Contains(pair.Key)) { why = "回执与队伍不符"; return false; }
                var value = pair.Value;
                if (pair.Key == party.Self)
                {
                    if (value != mine) { why = "本人回执与背包不符"; return false; }
                    continue;
                }
                if (!value.Valid || value.Dropped != mine.Dropped)
                { why = "装备箱部位不一致"; return false; }
                if ((won & value.Gained) != 0)
                { why = "同一装备箱有多名收件人"; return false; }
                won |= value.Gained;
                allPassed &= value.Passed;
                checkedIds++;
            }
            if (checkedIds != party.Count - 1) return false;
            if ((won | allPassed) != mine.Dropped)
            { why = "仍有装备箱未确认入包或全员放弃"; return false; }
            noDemand = allPassed;
            why = $"已入包 {BitOperations.PopCount((uint)won)} 件，全员放弃 {BitOperations.PopCount((uint)allPassed)} 件";
            return true;
        }
    }

    // A temporary role cannot follow a player to another team or leader.
    internal readonly record struct Choice(Role Role, Roster Roster)
    {
        internal Role Resolve(Roster now) =>
            now.HasLeader && now.Leader == Roster.Leader && Roster.SameParty(now) ? Role : Role.None;
    }

    internal enum Mode { Off, Once, Farm }
    internal enum Stage { Off, Inspect, Ready, Queue, Enter, Center, Fight, Won, Loot, Exit, Outside, Finish, Halt }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RollReceipts
    {
        private ulong g0, g1, g2, g3, g4, g5, g6, g7, g8, g9, g10, g11, g12, g13, g14, g15;
        private static ulong Key(DutyDrop d) => d.Valid && d.IsCoffer
            ? ((ulong)d.ChestId<<32) | ((ulong)d.Index<<16) | d.ItemId : 0;
        internal void Add(DutyDrop drop)
        {
            ulong k=Key(drop);
            if(k==0)return;
            if(g0==0){g0=k;return;}
            if(g1==0){g1=k;return;}
            if(g2==0){g2=k;return;}
            if(g3==0){g3=k;return;}
            if(g4==0){g4=k;return;}
            if(g5==0){g5=k;return;}
            if(g6==0){g6=k;return;}
            if(g7==0){g7=k;return;}
            if(g8==0){g8=k;return;}
            if(g9==0){g9=k;return;}
            if(g10==0){g10=k;return;}
            if(g11==0){g11=k;return;}
            if(g12==0){g12=k;return;}
            if(g13==0){g13=k;return;}
            if(g14==0){g14=k;return;}
            if(g15==0){g15=k;return;}
        }
        internal readonly bool Has(DutyDrop drop)
        {
            ulong k=Key(drop);
            return k!=0 && (g0==k || g1==k || g2==k || g3==k || g4==k || g5==k || g6==k || g7==k || g8==k || g9==k || g10==k || g11==k || g12==k || g13==k || g14==k || g15==k);
        }
    }

    // Only local Windows clients which independently armed this module can participate.
    // The leader gives each run a fresh id. The others must echo it before a queue request.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Signal
    {
        internal ulong Self, Leader;
        internal long Stamp, Generation, Round, Sequence;
        internal Mode Mode;
        internal Stage Step;
        internal Role Role;
        internal uint Job, Zone, Chest, Index, Item;
        internal int Attempt, Flags, Free, Missing, Need, Held, Greed, Quota;
        internal ulong Assigned;
        internal RollReceipts Receipts;
        internal long LastSettled;
        // Append only. Keep the original 256-byte receipt layout and use a new mapping.
        // A zero-initialized signal has unknown inventory, distinct from zero idols.
        internal int MissingParts, IdolStock, Keep, UsableHeld;
        internal const int IdolRewardRead = 1 << 15;
        internal readonly int Idols => IdolStock > 0 ? IdolStock - 1 : -1;
        internal readonly bool IdolSettled => Idols >= 0 && (Flags & IdolRewardRead) != 0;
        internal void ObserveIdols(int? count, bool settled)
        {
            IdolStock = count is >= 0 and < int.MaxValue ? count.Value + 1 : 0;
            if (settled && IdolStock != 0) Flags |= IdolRewardRead;
            else Flags &= ~IdolRewardRead;
        }
#if !BOZJA_CHECKS || BOZJA_BALANCE
        internal readonly IdolBalance.Member BalanceMember()
        {
            int usable = (Flags & (Helper | LastRun)) == 0 && Mode == Mode.Farm ? UsableHeld & 31 : 0;
            return new(Self, MissingParts, Quota, Held | usable, usable, Idols, Keep, (Flags & Helper) != 0);
        }
#endif
        internal readonly string IdolLabel()
        {
            if (Idols < 0 || (Step is Stage.Won or Stage.Loot or Stage.Exit) && !IdolSettled) return "  ·  雕像待核";
            string info = $"  ·  雕像 {Idols} 枚" + (Keep > 0 ? $"（留 {Keep}）" : "");
#if !BOZJA_CHECKS || BOZJA_BALANCE
            if ((Flags & (InventoryKnown | Helper)) == InventoryKnown &&
                (MissingParts & FarmTiming.Present) != 0 && (Quota & FarmTiming.Present) != 0)
            {
                int can = IdolBalance.Affordable(BalanceMember(), IdolBalance.Prices);
                if (can >= 0) info += $"  ·  可换缺件 {can} 件";
            }
#endif
            return info;
        }
        internal const int InventoryKnown = 1, ReadyToExit = 2, CombatReady = 4, RotationOn = 8,
            TakeAll = 16, WantsRun = 32, Settled = 64, CofferSeen = 128, QueueSent = 256, GoalsDone = 512, GoalsPending = 1024, Helper = 8192, LastRun = 16384, LowSpace = 1<<24;
        internal const int SettleInvite = 1 << 11;
        internal const int PreparationCancelled=1<<23;
        internal bool Has(int bits) => (Flags & bits) == bits;
        // Low bits are all missing slots. Farm also requires an available job,
        // room for that item and no coffer of the same type. Keep unknown slots unsealed.
        // An invitation to settle carries no demand until this character's scan has succeeded.
        internal int WantedBoxes => Has(Helper) ? 0 : !Has(InventoryKnown) ? (Has(SettleInvite) ? 0 : 31) :
            Need & ~Held & (Mode == Mode.Farm ? Need >> 8 : 31) & 31;
        internal bool Current(long now) => Generation > 0 && Stamp > 0 && now >= Stamp && now-Stamp < 3500;
    }

    // One ledger per run. Before sealing, Receipts are positive rolls. After
    // sealing, Receipts are the complete item identities, never evidence to roll.
    internal sealed class BoxLedger
    {
        private const int Seal = 0x42000000;
        private const int Mask = 31;
        private readonly Dictionary<(uint Chest,uint Index),DutyDrop> seen = new();
        private readonly HashSet<(uint Chest,uint Index)> passes = new();
        private DutyDrop[] ordered = [];
        private bool broken, clean;
        private ulong local;
        private long round, sequence, generation;
        private uint ownGains, ownPass, ownBefore;
        internal string Reason { get; private set; } = "";
        internal int Count => seen.Count;
        internal int DropCounts
        {
            get { int sum=0; foreach(var d in ordered)sum+=1<<(5*(int)(d.ItemId-30137));return sum; }
        }
        internal int Passed { get; private set; }
        internal int Delivered { get; private set; }
        internal bool PassExpired { get; private set; }
        private string? passGap;
        private long gapSince, gapAt;
        internal static bool Prefer(Signal peer, DutyDrop drop) =>
            peer.Greed == 0 && peer.Receipts.Has(drop);

#if !BOZJA_CHECKS || BOZJA_BALANCE
        // The open ledger has Greed == 0 and no inventory proof yet. Chest/Item carry
        // only the one chest and an exact 0/1/2 slot proposal. Index stays zero. Prove
        // replaces all three with the settlement proof. Receipts are never repurposed.
        internal enum Ballot { Local, Wait, Yield }
        private const uint Seen=0x41000000u, Proposed=0x42000000u;
        private readonly record struct Voter(IdolBalance.Member Member,long Generation,
            uint Job,int Missing,int Need,int Free,int Limits);
        private Voter[]? roster;
        private int[]? picks;
        private bool independent, joint;
        private long agreeBy, receiptBy;
        private uint chestKey, offer, proposal;
        private int mine, selfOnly;
        private static Voter Input(in Signal s) => new(s.BalanceMember(),s.Generation,s.Job,
            s.Missing,s.Need,s.Free,s.Flags & (Signal.InventoryKnown|Signal.Helper|Signal.LowSpace|
            (127<<FarmTiming.SpaceShift)));
        private static bool Candidate(in Signal s)
        {
            if(s.Has(Signal.Helper))return true;
            if(!s.Has(Signal.InventoryKnown) || !s.IdolSettled || s.UsableHeld!=0 ||
               s.Has(Signal.LowSpace) || (s.MissingParts&FarmTiming.Present)==0 ||
               (s.Quota&FarmTiming.Present)==0)return false;
            int n=0,want=0;
            for(int i=0;i<5;++i)
            {
                int need=(s.MissingParts>>(5*i))&31, available=(s.Quota>>(5*i))&31;
                if(need>17 || available>need)return false;
                n+=need;
                if(available!=0 && (s.Held&(1<<i))==0)want|=1<<i;
            }
            return s.Missing==n && s.WantedBoxes==want;
        }

        private bool LocalOnly(ref Signal me)
        {
            independent=true;
            joint=false;
            if(me.Greed==0)me.Chest=me.Item=0;
            return false;
        }

        // Returns true only during the bounded announcement barrier. A participant
        // that has offered a snapshot may never replace it during the same run.
        internal bool WaitForBallot(ReadOnlySpan<Signal> rows, ref Signal me, long now)
        {
            // Opening, walking to a chest and the first empty UI frame must not
            // disable coordination before the drops have actually appeared.
            if(ordered.Length==0)return false;
            if(independent || broken || me.Mode!=Mode.Farm || me.Step!=Stage.Loot ||
                me.Greed!=0 || me.Round<=0 || me.Sequence<=0 || rows.Length is <2 or >8 ||
                ordered.Length!=3 || me.Leader==0)return LocalOnly(ref me);
            if(roster==null)
            {
                chestKey=ordered[0].ChestId;
                uint parts=0,seenParts=0;
                for(int j=0;j<3;++j)
                {
                    var d=ordered[j];
                    if(d.ChestId!=chestKey || d.Index!=j || d.Count!=1 ||
                       d.Awarded || d.Rolled || d.LocalVote!=null)return LocalOnly(ref me);
                    uint part=d.ItemId-30137;
                    if(part>=5 || (seenParts&(1u<<(int)part))!=0 ||
                       (me.WantedBoxes&(1<<(int)part))!=0 && !d.CanNeed && !d.CanGreed)
                        return LocalOnly(ref me);
                    seenParts|=1u<<(int)part;
                    parts|=(part+1)<<(3*j);
                }
                offer=Seen|parts;
                roster=new Voter[rows.Length];
                for(int i=0;i<rows.Length;++i)roster[i]=Input(rows[i]);
                agreeBy=now+1800;
            }
            if(roster.Length!=rows.Length || (!joint && now>=agreeBy))return LocalOnly(ref me);
            mine=-1;
            bool leader=false,allSeen=true,allProposed=true;
            for(int i=0;i<rows.Length;++i)
            {
                ref readonly var r=ref rows[i];
                if(r.Self==0 || i>0 && rows[i-1].Self>=r.Self ||
                    r.Mode!=Mode.Farm || r.Step!=Stage.Loot || r.Leader!=me.Leader ||
                    r.Round!=me.Round || r.Sequence!=me.Sequence || !r.Current(now) ||
                    now-r.Stamp>1200 || r.Greed!=0 || r.Index!=0 || !Candidate(r) ||
                    roster[i]!=Input(r))return LocalOnly(ref me);
                if(r.Self==me.Self)mine=i;
                if(r.Self==me.Leader)leader=true;
                if(r.Chest==0 && r.Item==0){allSeen=false;allProposed=false;continue;}
                if(r.Chest!=chestKey || (r.Item!=offer &&
                    (r.Item&0xFF0001FFu)!=(Proposed|(offer&511u))))return LocalOnly(ref me);
                if(r.Item==offer)allProposed=false;
            }
            if(!leader || mine<0 || roster[mine]!=Input(me) || !Candidate(me))return LocalOnly(ref me);
            me.Chest=chestKey;
            me.Item=offer;
            if(!allSeen)return joint ? LocalOnly(ref me) : true;
            if(picks==null)
            {
                // Each row has now publicly frozen its own complete input. No local
                // estimate of another character's inventory or future idols is used.
                Span<IdolBalance.Member> members=stackalloc IdolBalance.Member[rows.Length];
                for(int i=0;i<rows.Length;++i)members[i]=roster[i].Member;
                Span<uint> ids=stackalloc uint[3];
                for(int j=0;j<3;++j)ids[j]=ordered[j].ItemId;
                Span<ulong> owners=stackalloc ulong[3];
                if(!IdolBalance.TryAssign(members,IdolBalance.Prices,ids,owners,gained:0))
                    return LocalOnly(ref me);
                picks=new int[3];
                proposal=Proposed|(offer&511u);
                for(int j=0;j<3;++j)
                {
                    int bit=1<<(int)(ids[j]-30137),winner=-1;
                    for(int i=0;i<rows.Length;++i)
                        if(rows[i].Self==owners[j] && (rows[i].WantedBoxes&bit)!=0)winner=i;
                    // A zero recommendation means the currency is sufficient, not
                    // that everyone has the item. Keep independent rolls for that slot.
                    if(owners[j]!=0 && winner<0)return LocalOnly(ref me);
                    picks[j]=winner;
                    proposal|=(uint)(winner+1)<<(9+4*j);
                }
            }
            me.Item=proposal;
            foreach(ref readonly var r in rows)
                if(r.Item!=offer && r.Item!=proposal)return LocalOnly(ref me);
            if(!allProposed)return joint ? LocalOnly(ref me) : true;
            if(!joint){joint=true;receiptBy=now+3000;}
            return false;
        }

        internal bool Recommended(DutyDrop d) => joint && picks!=null && d.IsCoffer &&
            d.ChestId==chestKey && d.Index<3 && ordered[d.Index].ItemId==d.ItemId && picks[d.Index]==mine;

        // Called only for a box the local live inventory still needs. A plan, a
        // submitted request, a sealed ledger or a different slot can never cause a pass.
        internal Ballot Defer(DutyDrop d,ReadOnlySpan<Signal> rows,long now)
        {
            if(!joint || independent || picks==null || roster==null ||
                !d.Valid || !d.IsCoffer || d.Count!=1 || d.Awarded || d.Rolled || d.LocalVote!=null ||
                d.ChestId!=chestKey || d.Index>=3 || ordered[d.Index].ItemId!=d.ItemId ||
                roster.Length!=rows.Length)return Ballot.Local;
            int winner=picks[d.Index];
            if(winner<0 || winner==mine || (selfOnly & (1<<(int)d.Index))!=0)return Ballot.Local;
            ref readonly var peer=ref rows[winner];
            if(peer.Chest!=chestKey || peer.Item!=proposal || peer.Greed!=0 ||
                peer.Step!=Stage.Loot || !peer.Current(now) || now-peer.Stamp>1200 ||
                peer.Has(Signal.Helper) || roster[winner]!=Input(peer) ||
                (peer.WantedBoxes&(1<<(int)(d.ItemId-30137)))==0)return Ballot.Local;
            if(Prefer(peer,d))return Ballot.Yield;
            if(now<receiptBy)return Ballot.Wait;
            selfOnly|=1<<(int)d.Index;
            return Ballot.Local;
        }
#endif

        internal void Withdraw(ref Signal me)
        {
            me.UsableHeld=0;
            me.Flags &= ~Signal.ReadyToExit;
            me.Greed = 0;
            me.Chest = me.Index = me.Item = 0;
            me.Receipts = default;
            local = 0;
            clean = false;
        }
        private bool Broken(string reason)
        {
            broken = true;
            Reason = reason;
            return false;
        }
        // Duplicate frames are allowed. Reusing a slot for another item is not.
        internal bool Observe(ReadOnlySpan<DutyDrop> list, ref Signal me)
        {
            Withdraw(ref me);
            if (broken) return false;
            clean = true;
            for (int i = 0; i < list.Length; ++i)
            {
                var d = list[i];
                if (!d.Valid) return Broken("战利品槽位身份不完整");
                if (!d.Awarded) clean = false;
                for (int j = 0; j < i; ++j)
                    if (d.ChestId == list[j].ChestId && d.Index == list[j].Index)
                        return Broken("同一战利品槽位重复");
                var key = (d.ChestId, d.Index);
                if (seen.TryGetValue(key, out var old) && old.ItemId != d.ItemId)
                    return Broken("已观察的装备箱槽位变更");
                if (!d.IsCoffer) continue;
                if (d.Count != 1) return Broken("唯一装备箱数量异常");
                if (seen.TryAdd(key,d))
                {
                    if (seen.Count > 16) return Broken("装备箱超出回执容量");
                    ordered = seen.Values.OrderBy(x=>x.ChestId).ThenBy(x=>x.Index).ToArray();
                }
                if (d.LocalVote == DutyVote.Pass) passes.Add(key);
                if (d.LocalVote is DutyVote.Need or DutyVote.Greed)
                    me.Receipts.Add(d);
            }
            Reason = "";
            return true;
        }

        // A pass may be visible only on the frame between the click and settlement.
        internal void RecallPass(Func<DutyDrop,DutyVote?> observed)
        {
            foreach (var d in ordered)
            {
                var key = (d.ChestId,d.Index);
                var actual = observed(d);
                if (actual == DutyVote.Pass) passes.Add(key);
                else if (actual != null) passes.Remove(key);
            }
        }

        // InventoryPort.Read(countsOnly:true) reads all four live bags. The
        // before snapshot must be an independent copy from before any roll.
        internal bool Prove(IReadOnlyDictionary<uint,int> before,
            IReadOnlyDictionary<uint,int> now, ref Signal me)
        {
            local = 0;
            me.Flags &= ~Signal.ReadyToExit;
            me.Greed = 0;
            me.Receipts = default;
            if (broken) return false;
            if (!clean || ordered.Length == 0)
            { Reason = "等待本轮装备箱清单及分配结算"; return false; }
            if (before == null || now == null || ReferenceEquals(before,now) ||
                me.Self == 0 || me.Round <= 0 || me.Sequence <= 0 || me.Generation <= 0)
            { Reason = "缺少本轮独立的背包快照或角色身份"; return false; }
            uint gained = 0, held = 0, passed = 0;
            for (int i=0; i<5; ++i)
            {
                uint id = 30137u+(uint)i;
                before.TryGetValue(id,out int a);
                now.TryGetValue(id,out int b);
                if (a is < 0 or > 1 || b is < 0 or > 1 || b < a)
                { Reason = "唯一装备箱数量异常或在分配中减少"; return false; }
                if (a==1) held |= 1u<<i;
                if (b>a) gained |= 1u<<i;
            }
            for (int i=0; i<ordered.Length; ++i)
            {
                var d = ordered[i];
                me.Receipts.Add(d);
                if (passes.Contains((d.ChestId,d.Index))) passed |= 1u<<i;
            }
            local=me.Self; round=me.Round; sequence=me.Sequence; generation=me.Generation;
            me.Index=ownBefore=held;
            me.Chest=ownPass=passed;
            me.Item=ownGains=gained;
            me.Greed=Seal | ordered.Length;
            Reason="";
            return true;
        }

#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
        // Requires the current, successful Prove. Chest is a slot bitmap here,
        // whereas the message, gains and VerifyNoDemand use item-kind bitmaps.
        internal bool TryPartyReceipt(in Signal me, out PartyReceipt receipt)
        {
            receipt = default;
            if (broken || !clean || local == 0 || ordered.Length is < 1 or > 3 ||
                me.Self != local || me.Generation != generation || me.Sequence != sequence ||
                me.Round != round || me.Greed != (Seal | ordered.Length) ||
                me.Index != ownBefore || me.Item != ownGains || me.Chest != ownPass ||
                (ownGains & ownBefore) != 0 || (ownPass >> ordered.Length) != 0)
                return false;
            int dropped = 0, explicitPass = 0;
            RollReceipts expected = default;
            for (int i = 0; i < ordered.Length; i++)
            {
                var d = ordered[i];
                if (!d.Valid || !d.IsCoffer || d.Count != 1 || d.ChestId != ordered[0].ChestId ||
                    i > 0 && d.Index <= ordered[i - 1].Index) return false;
                int bit = 1 << (int)(d.ItemId - 30137);
                if ((dropped & bit) != 0) return false;
                dropped |= bit;
                bool passed = (ownPass & (1u << i)) != 0;
                if (passed != passes.Contains((d.ChestId, d.Index))) return false;
                if (passed) explicitPass |= bit;
                expected.Add(d);
            }
            if (!expected.Equals(me.Receipts) || ((int)ownGains & (~dropped | explicitPass)) != 0)
                return false;
            receipt = new PartyReceipt(dropped, (int)ownGains, explicitPass);
            return true;
        }
#endif
        // After sealing, Index only contains the pre-roll physical bag mask.
        // Agreed checks the seal, round, identities and actual passes before using this mask.
        internal static int NoDemand(ReadOnlySpan<Signal> rows)
        {
            int mask=Mask;
            foreach(ref readonly var row in rows) mask &= ~row.WantedBoxes | (int)row.Index;
            return mask;
        }

        // Caller must also check team.Complete, the expected roster, epochs
        // and the usual stable ReadyToExit barrier. Never count votes as items.
        internal bool Agreed(ReadOnlySpan<Signal> rows, long now, int allPassMask, out string why)
        {
            Delivered=Passed=0;
            PassExpired=false;
            var previousGap=passGap;
            passGap=null;
            why="等待全员核对本轮战利品和背包";
            if (broken || !clean || local==0 || ordered.Length==0 ||
                rows.Length is < 2 or > 8 || (allPassMask & ~Mask)!=0) return false;
            bool selfSeen=false, leaderSeen=false;
            uint allPassed=(1u<<ordered.Length)-1;
            for (int p=0;p<rows.Length;++p)
            {
                ref readonly var row=ref rows[p];
                if (row.Self==0 || !row.Current(now) || now-row.Stamp>1200 ||
                    row.Round!=round || row.Sequence!=sequence || row.Leader!=rows[0].Leader ||
                    row.Mode is not (Mode.Once or Mode.Farm) || row.Mode!=rows[0].Mode ||
                    row.Step is not (Stage.Loot or Stage.Exit or Stage.Outside) ||
                    row.Step==Stage.Outside && !row.Has(Signal.Settled | Signal.ReadyToExit) ||
                    row.Step==Stage.Exit && !row.Has(Signal.ReadyToExit) ||
                    row.Greed!=(Seal|ordered.Length) || (row.Chest>>ordered.Length)!=0 ||
                    (row.Item|row.Index)>Mask || (row.Item&row.Index)!=0) return false;
                for(int j=0;j<p;++j) if(rows[j].Self==row.Self)return false;
                if(row.Self==row.Leader)leaderSeen=true;
                if(row.Self==local)
                {
                    if(row.Generation!=generation || row.Item!=ownGains ||
                        row.Index!=ownBefore || row.Chest!=ownPass)return false;
                    selfSeen=true;
                }
                foreach(var d in ordered)
                    if(!row.Receipts.Has(d)){why="各端装备箱来源或槽位不一致";return false;}
                allPassed &= row.Chest;
            }
            if(!selfSeen || !leaderSeen)return false;
            int delivered=0, skipped=0;
            for(int kind=0;kind<5;++kind)
            {
                int bit=1<<kind;
                uint mustReceive=0;
                for(int i=0;i<ordered.Length;++i)
                {
                    if(ordered[i].ItemId!=30137u+(uint)kind)continue;
                    if((allPassMask&bit)!=0 && (allPassed&(1u<<i))!=0){++skipped;continue;}
                    mustReceive |= 1u<<i;
                }
                int expected=System.Numerics.BitOperations.PopCount(mustReceive);
                int actual=0;
                for(int p=0;p<rows.Length;++p)
                {
                    if((rows[p].Item&bit)==0)continue;
                    ++actual;
                    if ((mustReceive & ~rows[p].Chest)==0)
                    { why="背包新增与已放弃槽位矛盾"; return false; }
                }
                // Loss of a live slot is never evidence of a pass. Bound only the
                // no-demand, no-gain case after every peer has sealed matching slots.
                if(actual==0 && expected>0 && (allPassMask&bit)!=0)
                {
                    int i=System.Numerics.BitOperations.TrailingZeroCount(mustReceive);
                    var d=ordered[i];
                    int count=0;
                    foreach(ref readonly var row in rows)
                        if((row.Chest&(1u<<i))!=0)++count;
                    why=$"物品 {d.ItemId} 箱 {d.ChestId} 格 {d.Index} 数量 {d.Count} 已清表，无新增，放弃回读 {count}/{rows.Length}";
                    if(previousGap!=why || now<gapAt || now-gapAt>1200) gapSince=now;
                    passGap=why;
                    gapAt=now;
                    PassExpired=now-gapSince>=12_000;
                    return false;
                }
                if(actual!=expected)
                { why=$"等待装备箱 {30137+kind} 入包，已确认 {actual}/{expected}"; return false; }
                // Multiple identical unique boxes must be covered by different
                // recipients. Do not invent a winner for an ambiguous pair.
                if(expected>1 && !Match(rows,bit,mustReceive,0))
                { why="同种装备箱未能逐个对应不同收件人";return false; }
                delivered+=actual;
            }
            Delivered=delivered;
            Passed=skipped;
            why=$"已确认入包 {Delivered}，全员明确放弃 {Passed}";
            return delivered+skipped==ordered.Length;
        }
        private static bool Match(ReadOnlySpan<Signal> rows, int bit, uint todo, int start)
        {
            if(todo==0)return true;
            int p=start;
            while(p<rows.Length && (rows[p].Item&bit)==0)++p;
            if(p>=rows.Length)return false;
            for(uint choices=todo & ~rows[p].Chest;choices!=0;choices&=choices-1)
            {
                uint one=choices & (~choices+1u);
                if(Match(rows,bit,todo ^ one,p+1))return true;
            }
            return false;
        }
    }

    // Display only. Does not participate in queue, vote, item use or settlement.
    internal sealed class FarmTiming
    {
        internal const int Present=1<<25, Observed=1<<26, SpaceShift=16;
        internal static int Pack(ReadOnlySpan<byte> eligible,bool observed)
        {
            if (eligible.Length!=5) return 0;
            int value=Present | (observed?Observed:0);
            for (int i=0;i<5;i++)
            {
                if(eligible[i]>17) return 0;
                value |= eligible[i]<<(i*5);
            }
            return value;
        }
        // Only the upcoming duty needs space now. Missing gear may be stored between runs.
        internal const int RewardSlots=7;
        internal static int NextSpace(int free,int reserve) => free-reserve-RewardSlots;
        internal static int NextSpace(Signal s) => NextSpace(s.Free,(s.Flags>>SpaceShift)&127);
        private const int Window=12;
        private readonly long[] elapsed = new long[Window];
        private readonly int[] loot = new int[Window];
        private readonly int[] counts = new int[5];
        private readonly int[] cached = [-1,-1,-1,-1,-1];
        private int samples, next, pendingLoot, middle, lower, upper;
        private long started, round, finished;
        private string summary="";
        private long updateAt;
        internal int Samples => samples;
        internal int Median => middle;
        internal int Least => lower;
        internal int Most => upper;
        internal long Mean => samples==0 ? 300_000 : (long)elapsed.Take(samples).Average();
        internal void Settled(long id,int drops)
        {
            if(id==round && round>0 && drops>0){finished=id;pendingLoot=drops;}
        }
        internal void Queue(long id,long previous,long now)
        {
            if(id<=0 || now<=0 || id==round)return;
            if(previous==round && finished==round && round>0 && started>0 && now>started && pendingLoot>0)
            {
                elapsed[next]=now-started;
                loot[next]=pendingLoot;
                next=(next+1)%Window;
                samples=Math.Min(Window,samples+1);
                cached[0]=-1;
            }
            round=id;started=now;finished=0;pendingLoot=0;updateAt=0;
        }
        internal static string Duration(long ms)
        {
            long sec=Math.Max(0,(ms+999)/1000);
            if(sec<60)return sec+" 秒";
            if(sec<3600)return sec/60+" 分"+(sec%60==0?"":sec%60+" 秒");
            return sec/3600+" 小时"+(sec%3600/60==0?"":sec%3600/60+" 分");
        }
        // Resample whole drops, not five independent probabilities. Before enough
        // observations accumulate, mix in all ten possible distinct 3-of-5 sets.
        private static readonly int[] Prior = [7,11,13,14,19,21,22,25,26,28];
        private void Simulate()
        {
            if(counts.AsSpan().SequenceEqual(cached))return;
            counts.CopyTo(cached,0);
            var rng=new Random(725);
            Span<int> rounds=stackalloc int[192];
            Span<int> left=stackalloc int[5];
            for(int k=0;k<rounds.Length;k++)
            {
                counts.CopyTo(left);
                int total=counts.Sum(), n=0;
                while(total>0 && n<1200)
                {
                    n++;
                    int draw=rng.Next(10+samples);
                    if(draw<10)
                    {
                        int mask=Prior[draw];
                        for(int i=0;i<5;i++)
                            if(left[i]>0 && (mask&(1<<i))!=0){left[i]--;total--;}
                    }
                    else
                    {
                        int drops=loot[draw-10];
                        for(int i=0;i<5;i++)
                        {
                            int plus=Math.Min(left[i],(drops>>(5*i))&31);
                            left[i]-=plus;total-=plus;
                        }
                    }
                }
                rounds[k]=n;
            }
            rounds.Sort();
            lower=rounds[19];middle=rounds[96];upper=rounds[172];
        }
#if !BOZJA_CHECKS || BOZJA_BALANCE
        // Keep the projection independent of queue and roll decisions. Cache the whole input,
        // including individual balances, so a transfer between players invalidates the estimate.
        private readonly IdolBalance.Member[] lastMembers = new IdolBalance.Member[8];
        private readonly int[] lastHistory = new int[Window], lastPrices = new int[5];
        private int memberCount, historyCount;
        private bool estimated, lastStop, postVictory;
        private long projectedAt, projectedRound;
        private string projected = "";
        private IdolBalance.Estimate estimate;
        private string Project(ReadOnlySpan<Signal> rows,long now,long activeRound,bool observed,bool last)
        {
            if (rows.Length is < 1 or > 8) return "等待队伍确认";
            bool settled = rows[0].Step is Stage.Won or Stage.Loot or Stage.Exit;
            Span<IdolBalance.Member> members = stackalloc IdolBalance.Member[rows.Length];
            for (int i=0;i<rows.Length;i++)
            {
                var s=rows[i];
                if ((s.Step is Stage.Won or Stage.Loot or Stage.Exit) != settled ||
                    (settled && !s.IdolSettled)) return "等待全员核对本轮雕像";
                if (!s.Has(Signal.Helper) && ((s.MissingParts & Present)==0 || s.Idols<0))
                    return "等待各端核对背包雕像和缺件";
                int j=i;
                while (j>0 && members[j-1].Self>s.Self) { members[j]=members[j-1];--j; }
                members[j]=s.BalanceMember();
            }
            var prices=IdolBalance.Prices;
            var history=loot.AsSpan(0,samples);
            bool changed=memberCount!=members.Length || historyCount!=samples ||
                !members.SequenceEqual(lastMembers.AsSpan(0,memberCount)) ||
                !history.SequenceEqual(lastHistory.AsSpan(0,historyCount)) || !prices.SequenceEqual(lastPrices);
            if (changed)
            {
                members.CopyTo(lastMembers); memberCount=members.Length;
                history.CopyTo(lastHistory); historyCount=samples;
                prices.CopyTo(lastPrices);
                estimated=IdolBalance.TryEstimate(members,prices,history,out estimate);
            }
            if (!estimated) return "库存或掉落记录待核对，暂不估时";
            if (!changed && now<projectedAt && projectedRound==activeRound &&
                lastStop==last && postVictory==settled) return projected;

            projectedAt=now+950; projectedRound=activeRound; lastStop=last; postVictory=settled;
            var a=estimate;
            lower=a.Balanced.Lower; middle=a.Balanced.Median; upper=a.Balanced.Upper;
            long mean=Mean, used=!settled && round==activeRound ? Math.Clamp(now-started,0,mean) : 0;
            long remaining=Math.Max(0,mean*middle-used);
            string span=middle==0 ? "现有奖励可覆盖目标，等待核实" :
                remaining==0 ? "等待本轮结算" :
                $"还需约 {Duration(remaining)}，预计 {DateTime.Now.AddMilliseconds(remaining):MM-dd HH:mm} 可换齐（未含兑换时间）";
            string pace=samples==0?"暂无完整轮次，暂按 5 分/轮":$"最近 {samples} 轮平均 {Duration(mean)}";
            string note=(observed?"  ·  只统计已查仓库":"")+(last?"  ·  本轮后停，按继续刷估算":"");
            return projected=$"全队 {a.Players} 人  ·  缺 {a.Missing} 件  ·  新箱可补 {a.HeldCredit} 件  ·  雕像可换 {a.Affordable} 件  ·  折算后还差 {a.Left} 件\n"+
                $"按缺件分配约 {middle} 轮（常见 {lower}–{upper} 轮），普通投点约 {a.Roll.Median} 轮  ·  {span}\n"+
                $"仅靠兑换和留存还缺 {a.Gap} 枚  ·  {pace}{note}";
        }
#endif
        internal string Display(ReadOnlySpan<Signal> rows,long now,long activeRound,long seq)
        {
            bool repaint=now>=updateAt;
            Array.Clear(counts);
            int players=0,missing=0;
            bool observed=false, last=false;
            foreach(var s in rows)
            {
                if(activeRound<=0 || seq<1 || !s.Current(now) || s.Round!=activeRound || s.Sequence!=seq || s.Mode!=Mode.Farm ||
                   s.Step is Stage.Inspect or Stage.Outside or Stage.Off or Stage.Finish or Stage.Halt)
                    {updateAt=0;return summary="全队装备预计用时  ·  等待全员核对本轮装备";}
                last |= s.Has(Signal.LastRun);
                if(s.Has(Signal.Helper))continue;
                if(!s.Has(Signal.InventoryKnown) || (s.Quota&Present)==0)
                    {updateAt=0;return summary="全队装备预计用时  ·  等待全员核对库存";}
                players++;missing+=s.Missing;observed|=(s.Quota&Observed)!=0;
                for(int i=0;i<5;i++)if((s.Held&(1<<i))==0)counts[i]+=(s.Quota>>(i*5))&31;
            }
#if !BOZJA_CHECKS || BOZJA_BALANCE
            // Older standalone timing fixtures carry only the pre-existing quota.
            // A known zero is represented by Pack([0,0,0,0,0],...), not by default.
            foreach(var s in rows)
                if (!s.Has(Signal.Helper) && (s.MissingParts&Present)!=0)
                {
                    cached[0]=-1;
                    updateAt=0;
                    return Project(rows,now,activeRound,observed,last);
                }
#endif
            if(!repaint && counts.AsSpan().SequenceEqual(cached) && !last && players>0 && missing>0)return summary;
            updateAt=now+950;
            if(players==0)return summary="全队打工，无装备收集目标";
            int total=counts.Sum();
            if(total==0)
                return summary=missing==0?"全员装备未见缺件，等待最终核对"+(observed?"（只统计已查仓库）":""):$"仍缺 {missing} 件，当前没有可刷部位，请查看职业与空位";
            Simulate();
            long mean=Mean, used=round==activeRound?Math.Clamp(now-started,0,mean):0;
            long remaining=Math.Max(0,mean*middle-used);
            string finish=remaining==0?"等待本轮结算":$"约 {Duration(remaining)}，预计 {DateTime.Now.AddMilliseconds(remaining):MM-dd HH:mm} 刷完";
            if(missing>total)finish+=remaining==0?"，全收集时间待定":"当前可补的装备，全收集时间待定";
            string pace=samples==0?"暂无完整轮次，暂按 5 分/轮":$"最近 {samples} 轮均用时 {Duration(mean)}（含排队、分配、开箱和换职）";
            string note=(missing>total?$"  ·  另 {missing-total} 件暂不可刷":"")+(observed?"  ·  只统计已查仓库":"")+(last?"  ·  本轮后停，时间按继续刷估算":"");
            return summary=$"全队 {players} 人装备  ·  待刷 {total} 件  ·  {finish}\n"+
                $"约 {middle} 轮（常见 {lower}–{upper} 轮）  ·  {pace}\n"+
                $"缺件  头 {counts[0]}  身 {counts[1]}  手 {counts[2]}  腿 {counts[3]}  脚 {counts[4]}{note}";
        }
    }

    internal static class RedemptionVote
    {
        // Team members share these slots locally. These bits can veto a
        // queue. They never authorize a purchase, which requires a local preview.
        internal const int Offer=1<<27, Acknowledge=1<<28, Funded=1<<29, Only=1<<30;
        internal enum Result { Farm, Echo, Wait, End, Pending }
        internal static bool NeedsCheck(in Signal s) => !s.Has(Signal.Helper) &&
            (!s.Has(Signal.InventoryKnown) || s.Has(Signal.GoalsPending) ||
             (s.Has(Offer) ? s.Missing<=0 || s.Has(Signal.GoalsDone) : !s.Has(Signal.GoalsDone)));
        internal static Result Decide(Roster p, ReadOnlySpan<Signal> peers, in Signal self, long now)
        {
            bool accepted=self.Has(Acknowledge);
            Result unavailable=accepted ? Result.Wait : Result.Farm;
            if(!p.HasLeader || self.Mode!=Mode.Farm || self.Step!=Stage.Ready || self.Self!=p.Self ||
                self.Leader!=p.Leader || self.Generation<=0 || self.Round<=0 || self.Sequence<=0 ||
                peers.Length!=p.Count || self.Has(Signal.LastRun))return unavailable;
            bool any=false,all=true,local=false,pending=false;
            for(int i=0;i<peers.Length;i++)
            {
                ref readonly var x=ref peers[i];
                if(!x.Current(now) || now-x.Stamp>1200 || !p.Contains(x.Self) ||
                    x.Round!=self.Round || x.Sequence!=self.Sequence || x.Leader!=p.Leader ||
                    x.LastSettled!=self.LastSettled || x.Has(Signal.LastRun))return unavailable;
                for(int j=0;j<i;j++)if(peers[j].Self==x.Self)return unavailable;
                if(x.Self==self.Self)
                {
                    if(x.Generation!=self.Generation || x.Flags!=self.Flags || x.Mode!=self.Mode ||
                        x.Step!=self.Step || x.Missing!=self.Missing)return unavailable;
                    local=true;
                }
                bool ack=x.Has(Acknowledge);
                if(!(x.Step==Stage.Ready && x.Mode==Mode.Farm || ack && x.Mode==Mode.Off &&
                       x.Step is Stage.Inspect or Stage.Finish))return unavailable;
                if(!x.Has(Signal.Helper))
                {
                    if(!x.Has(Signal.InventoryKnown))return unavailable;
                    if(x.Has(Offer) && x.Missing>0)any=true;
                    else if(x.Missing!=0 || x.Has(Signal.WantsRun))return unavailable;
                    pending|=NeedsCheck(x);
                }
                all&=ack;
            }
            if(!any || !local)return unavailable;
            if(pending)return Result.Pending;
            return !accepted ? Result.Echo : all ? Result.End : Result.Wait;
        }
    }

    internal sealed class Team : IDisposable
    {
        private const int Stride = 272;
        internal readonly Roster Party;
        internal readonly ulong[] Ids;
        internal readonly Signal[] Rows;
        internal interface ITransport : IDisposable
        {
            // Framework thread. Never wait for a peer. A missing row is default.
            bool Exchange(Signal local, long now, Span<Signal> rows);
        }
        private readonly ITransport transport;
        private int disposed;
        internal int Fresh { get; private set; }
        internal bool Complete => Fresh == Ids.Length;
        internal bool PreparationStopped => transport is LocalTransport { PreparationStopped:true };
        internal void BeginPreparation()
        {
            if(transport is LocalTransport local)local.BeginPreparation();
        }
        internal Signal Leader => Rows[Array.IndexOf(Ids, Party.Leader)];
        internal Team(Roster party, string build, ITransport? adapter = null)
        {
            if (!party.HasLeader || Marshal.SizeOf<Signal>() != Stride) throw new ArgumentException(nameof(party));
            Party = party;
            Ids = new ulong[party.Count];
            for (int i=0;i<Ids.Length;i++) Ids[i] = party[i];
            Array.Sort(Ids);
            int own = Array.IndexOf(Ids, party.Self);
            Rows = new Signal[Ids.Length];
            transport = adapter ?? new LocalTransport(Ids, own, build);
        }

        internal bool Publish(Signal s, long now)
        {
            Fresh=0;
            if(disposed!=0 || s.Self!=Party.Self || s.Leader!=Party.Leader || s.Generation<=0) return false;
            s.Stamp=now;
            if(!transport.Exchange(s,now,Rows))return false;
            for(int i=0;i<Ids.Length;i++)
            {
                ref Signal peer=ref Rows[i];
                if(peer.Self!=Ids[i] || peer.Leader!=s.Leader || !peer.Current(now))peer=default;
                else Fresh++;
            }
            return true;
        }

        internal static bool CanQueue(Roster p, ReadOnlySpan<Signal> members, long now, long round,
            Mode mode, int sequence, out string reason, bool submitting=false)
        {
            reason = "等待全队就绪";
            if (!p.IsLeader || round<=0 || sequence<1 || members.Length!=p.Count ||
                mode is not (Mode.Once or Mode.Farm)) return false;
            int catchers=0, runners=0;
            for(int i=0;i<members.Length;++i)
            {
                var x=members[i];
                if (!x.Current(now) || x.Round!=round || x.Sequence!=sequence || x.Leader!=p.Leader ||
                    !p.Contains(x.Self) || x.Step!=(submitting?Stage.Queue:Stage.Ready) || x.Mode!=mode || x.Zone is 0 or Territory ||
                    (submitting ? now-x.Stamp>1200 || !x.Has(Signal.RotationOn) || x.Has(Signal.QueueSent) : x.Has(Signal.LastRun)) ||
                    x.LastSettled!=members[0].LastSettled ||
                    x.Job==0 || x.Has(RedemptionVote.Acknowledge) || x.Has(RedemptionVote.Only) || !x.Has(Signal.CombatReady) || x.Has(Signal.LowSpace) || x.Free<1) return false;
                for (int j=0;j<i;j++) if (members[j].Self==x.Self) return false;
                if (x.Role==Role.Catch) catchers++;
                else if(x.Role!=Role.Damage) return false;
                if (mode==Mode.Farm && !x.Has(Signal.Helper) && !x.Has(Signal.InventoryKnown)) { reason="有队员的库存还不完整"; return false; }
                if (!x.Has(Signal.Helper) && x.Has(Signal.WantsRun) && !x.Has(RedemptionVote.Funded) && !x.Has(RedemptionVote.Offer)) runners++;
            }
            if (catchers!=1) { reason="请全队只选一名接刀位"; return false; }
            if (mode==Mode.Farm && runners==0) { reason="全队已无可刷取的缺件"; return false; }
            reason=string.Empty;
            return true;
        }

        public void Dispose()
        {
            if(Interlocked.Exchange(ref disposed,1)==0)transport.Dispose();
        }

        private sealed class LocalTransport : ITransport
        {
            private readonly ulong[] Ids;
            private readonly int own;
            private readonly MemoryMappedFile map;
            private readonly MemoryMappedViewAccessor view;
            private readonly Mutex gate;
            private long generation;
            private Mode preparing;
            private long initialStops;
            internal bool PreparationStopped { get; private set; }
            // A new command may follow Finish before its next periodic publication.
            internal void BeginPreparation() => preparing=Mode.Off;
            internal LocalTransport(ulong[] ids, int index, string build)
            {
                Ids=ids;
                own=index;
                // Keep Signal and the receipt slots unchanged. Two stop counters per leader
                // follow the rows, one each for Once and Farm. Use a distinct map layout.
                var name = @"Local\Omni.BozjaDuo." + build + ".prepare1." + string.Join(".",Ids.Select(id=>id.ToString("X")));
                int bytes=(Stride+2*sizeof(long))*Ids.Length;
                map = MemoryMappedFile.CreateOrOpen(name, bytes, MemoryMappedFileAccess.ReadWrite);
                try
                {
                    view = map.CreateViewAccessor(0,bytes);
                    try { gate = new Mutex(false, name+".guard"); }
                    catch { view.Dispose(); throw; }
                }
                catch { map.Dispose(); throw; }
            }

            private bool TryLock()
            {
                try { return gate.WaitOne(0); }
                catch (AbandonedMutexException) { return true; }
            }

            // Under the same gate as the row write. Before a round is echoed, only
            // a stop *since our own first matching preparation* can cancel it.
            // Repeated idle heartbeats and the resulting peer cancellations never
            // advance this counter. A late joiner takes a new baseline.
            private void ObservePreparation(in Signal s)
            {
                Mode next=s.Sequence==1 && s.LastSettled==0 && s.Zone!=Territory &&
                    s.Step is (Stage.Inspect or Stage.Ready) ? s.Mode : Mode.Off;
                PreparationStopped=false;
                var kind=next==Mode.Off ? preparing : next;
                if(kind is not (Mode.Farm or Mode.Once))return;
                int leader=Array.IndexOf(Ids,s.Leader);
                int slot=Stride*Ids.Length+(leader*2+(kind==Mode.Farm?1:0))*sizeof(long);
                long stops=view.ReadInt64(slot);
                if(next!=Mode.Off)
                {
                    if(preparing!=next)initialStops=stops;
                    PreparationStopped=initialStops!=stops;
                }
                else if(s.Step==Stage.Halt && s.Has(Signal.PreparationCancelled) && initialStops==stops)
                    view.Write(slot,stops+1);
                preparing=next;
            }

            public bool Exchange(Signal s,long now,Span<Signal> rows)
            {
                if(!TryLock())return false;
                try
                {
                    view.Read(own*Stride,out Signal prev);
                    if(prev.Self==s.Self && prev.Generation!=s.Generation && prev.Current(now))return false;
                    generation=s.Generation;
                    ObservePreparation(s);
                    view.Write(own*Stride,ref s);
                    for(int i=0;i<Ids.Length;i++)view.Read(i*Stride,out rows[i]);
                    return true;
                }
                finally { gate.ReleaseMutex(); }
            }

            public void Dispose()
            {
                try
                {
                    if (generation!=0 && TryLock())
                    {
                        try
                        {
                            view.Read(own*Stride,out Signal s);
                            // Leave a short-lived stop signal for peers to observe on unload.
                            if(s.Generation==generation && s.Self==Ids[own] && s.Step!=Stage.Halt)
                            {
                                s=default;
                                view.Write(own*Stride,ref s);
                            }
                        }
                        finally { gate.ReleaseMutex(); }
                    }
                }
                finally { gate.Dispose(); view.Dispose(); map.Dispose(); }
            }
        }
    }

    internal static class BozjaLoot
    {
        // CN Item, ClassJobCategory and MirageStoreSetItem. Order is equipment order,
        // not ClassJob ID order. In particular, DRK comes before MCH.
        internal static readonly uint[] Boxes = [30137, 30138, 30139, 30140, 30141];
        internal static readonly uint[] Jobs = [19,20,21,22,23,24,25,27,28,30,32,31,33,34,35,37,38];
        internal const uint Card = 29993, CardRow = 293, Idol = 30227;
        internal const int TotalGear = 85;
        // Bit index follows the CN item row order above. Zero preserves all existing configurations.
        internal const int AllTargetJobs = (1 << 17) - 1;
        internal static bool ValidTargets(int mask) => (mask & ~AllTargetJobs) == 0;
        internal static bool Restricted(int mask) => mask != 0 && mask != AllTargetJobs;
        internal static bool TargetsJob(int mask, uint job)
        {
            int j=Array.IndexOf(Jobs,job);
            return j>=0 && ValidTargets(mask) && (mask==0 || (mask & (1 << j))!=0);
        }
        internal static bool TargetsGear(int mask, uint item) =>
            item is >= 30142 and <= 30226 && ValidTargets(mask) &&
            (mask == 0 || (mask & (1 << (int)((item-30142)/5))) != 0);
        internal static int TargetSize(int mask) => mask == 0 ? TotalGear :
            System.Numerics.BitOperations.PopCount((uint)(mask & AllTargetJobs)) * 5;

        internal static uint Gear(uint box, uint job)
        {
            int slot = Array.IndexOf(Boxes, box), row = Array.IndexOf(Jobs, job);
            return slot < 0 || row < 0 ? 0 : (uint)(30142 + 5 * row + slot);
        }

        internal enum Step { Unknown, Full, Complete, Farm, Switch, Open, NoJob, Retrieve, ArmoryFull }
        internal enum Vote { Wait, Greed, Pass, Done }
        internal sealed record Decision(ulong Owner, Step Action, uint Box, uint Job, uint Item,
            int Known, int Missing, byte[] Need, byte[] Eligible, byte Held, int? Idols, int? Cards)
        {
            // Keep collection totals global. Only goals, costs and votes use the selected rows.
            internal int TargetJobsMask { get; init; }
            internal int OtherKnown { get; init; }
            internal int OtherMissing { get; init; }
            internal int TargetTotal => TargetSize(TargetJobsMask);
            internal int TargetOwned => Known - OtherKnown - Missing;
            internal int Unknown => TargetTotal - Known + OtherKnown;
            // Advice for this character's selected jobs, separate from the queue reserve.
            internal int SuggestedSlots => Missing+2;
            internal int Owned => Known - Missing - OtherMissing;
        }

        // A job and a coffer type are only a suggestion. Neither the weapon slot nor
        // permission to use an item is cached here. One table covers all 32 possible
        // subsets of the five coffer types, including a split between party members.
        internal sealed class OpeningOrder
        {
            private readonly ulong owner;
            private readonly uint current;
            private readonly byte[] masks;
            private readonly (uint Box,uint Job)[] first=new (uint,uint)[32];

            internal OpeningOrder(ulong actor,uint active,byte[] eligible)
            {
                owner=actor;
                current=active;
                masks=(byte[])eligible.Clone();
                // Empty the current job's eligible coffers first, then minimize the
                // number of additional jobs. On equal cost prefer the broadest batch,
                // then the existing job and equipment order.
                int[] changes=new int[32];
                for(int want=1;want<32;want++)
                {
                    int best=32,width=0;
                    for(int j=0;j<Jobs.Length;j++)
                    {
                        int take=want&masks[j];
                        if(take==0)continue;
                        int cost=changes[want^take]+(Jobs[j]==active?0:1);
                        int n=System.Numerics.BitOperations.PopCount((uint)take);
                        if(Jobs[j]!=active && (cost>best || cost==best && n<=width))continue;
                        best=cost;width=n;
                        first[want]=(Boxes[System.Numerics.BitOperations.TrailingZeroCount((uint)take)],Jobs[j]);
                        if(Jobs[j]==active)break;
                    }
                    changes[want]=best;
                }
            }

            internal bool Matches(ulong actor,uint active,byte[] eligible) =>
                owner==actor && current==active && masks.SequenceEqual(eligible);
            internal (uint Box,uint Job) First(int subset) => first[subset];
        }

        // One character, one immutable inventory sample. owned() covers gear in all
        // verified stores, including individual unlocked outfit slots. null = unknown.
        // bag() is the four regular bags only. canSwitch() includes the current job.
        internal static Decision Plan(ulong owner, uint currentJob, Func<uint,int?> owned,
            Func<uint,int?> bag, Func<uint,bool> canSwitch, int? freeSlots, int reserve,
            Func<uint,int>? freeArmoryByItem = null, Func<uint,bool>? canOpen = null,
            OpeningOrder? prepared = null, int targetJobsMask = 0)
        {
            byte[] need = new byte[5], eligible = new byte[5];
            byte held = 0;
            int known = 0, missing = 0, otherKnown = 0, otherMissing = 0;
            int? idols = null, cards = null;
            Decision Result(Step action, uint box = 0, uint job = 0) =>
                new(owner, action, box, job, Gear(box, job), known, missing, need, eligible, held, idols, cards)
                { TargetJobsMask=targetJobsMask, OtherKnown=otherKnown, OtherMissing=otherMissing };
            if (owner == 0 || currentJob == 0) return Result(Step.Unknown);
            idols = owned(Idol) is >= 0 and int n ? n : null;
            cards = owned(Card) is >= 0 and int c ? c : null;

            // Do not turn inaccessible storage or a cross-frame disagreement into zero.
            // Only a coffer in the four regular bags occupies the personal loot slot.
            // Remote counts remain visible and still participate in snapshot consistency checks.
            bool uncertain = false;
            int unknownBoxes = 0;
            for (int i = 0; i < Boxes.Length; ++i)
            {
                int? all = owned(Boxes[i]), local = bag(Boxes[i]);
                if (local is > 0) held |= (byte)(1 << i);
                if (all is null && local is 0 or 1)
                    unknownBoxes |= 1 << i;
                else if (all is null or < 0 || local is null or < 0 or > 1 || local > all) uncertain = true;
            }

            uint blocked = 0;
            int ready = 0;
            byte[] masks = new byte[Jobs.Length];
            bool armoryUnknown = false;
            bool farmable = false;
            for (int j = 0; j < Jobs.Length; ++j)
            {
                uint candidate = Jobs[j];
                bool selected = TargetsJob(targetJobsMask,candidate);
                bool available = selected && canSwitch(candidate);
                for (int i = 0; i < Boxes.Length; ++i)
                {
                    uint id = Boxes[i];
                    uint gear = Gear(id, candidate);
                    int? count = owned(gear);
                    if (count is null or < 0) continue;
                    ++known;
                    if (!selected)
                    {
                        ++otherKnown;
                        if (count == 0) ++otherMissing;
                        continue;
                    }
                    if (count > 0) continue;
                    ++missing;
                    ++need[i];
                    if (!available) continue;
                    // Retain old coffers as owned for deduplication, but never let an
                    // unrelated carried coffer mask this run's eligible items.
                    bool reserved = (held & (1 << i)) != 0 && canOpen?.Invoke(id) == false;
                    int space = freeArmoryByItem?.Invoke(gear) ?? 1;
                    if (space <= 0)
                    {
                        if (reserved) continue;
                        if (space < 0) armoryUnknown = true;
                        if (blocked == 0 || (held & (1 << i)) != 0) blocked = id;
                        continue;
                    }
                    ++eligible[i];
                    masks[j] |= (byte)(1 << i);
                    if (reserved) continue;
                    if ((held & (1 << i)) == 0) farmable = true;
                    else ready |= 1 << i;
                }
            }

            if (!ValidTargets(targetJobsMask) || known-otherKnown != TargetSize(targetJobsMask))
                return Result(Step.Unknown);
            // Only an uncertain coffer for an actually missing slot affects this plan.
            // A malformed bag count or contradictory source is still rejected below.
            for (int i=0; i<5; ++i)
                if ((unknownBoxes & (1 << i)) != 0 && need[i] != 0) return Result(Step.Unknown);
            if (uncertain || freeSlots is null or < 0 or > 140 || reserve is < 0 or > 140)
                return Result(Step.Unknown);
            if (missing == 0) return Result(Step.Complete);
            if (freeSlots <= reserve) return Result(Step.Full);
            if (ready != 0)
            {
                // Every bit comes from a fresh local coffer and the caller's current
                // authorization. A changed job, armory or missing item re-plans here.
                if (prepared == null || !prepared.Matches(owner,currentJob,masks))
                    prepared = new OpeningOrder(owner,currentJob,masks);
                var (box,job) = prepared.First(ready);
                return Result(job == currentJob ? Step.Open : Step.Switch, box, job);
            }
            if (blocked != 0 && (!farmable || (held & (1 << Array.IndexOf(Boxes, blocked))) != 0))
                return Result(armoryUnknown ? Step.Unknown : Step.ArmoryFull, blocked);
            return Result(farmable ? Step.Farm : Step.NoJob);
        }

        // confirmedOtherGreed must be a separately observed, non-pass roll for
        // this exact duty, chest, slot and item. A dispatched command is insufficient.
        internal static Vote DecideVote(Decision self, uint box, bool canGreed, bool rolled,
            bool awarded, bool confirmedOtherGreed = false)
        {
            int i = Array.IndexOf(Boxes, box);
            if (i < 0) return Vote.Wait;
            if (rolled || awarded) return Vote.Done;
            if (self.Owner == 0 || self.Unknown != 0 || self.Action == Step.Unknown) return Vote.Wait;
            if (self.Need[i] == 0) return confirmedOtherGreed ? Vote.Pass : Vote.Wait;
            if (self.Action == Step.Full || !canGreed || self.Eligible[i] == 0 ||
                (self.Held & (1 << i)) != 0) return Vote.Wait;
            return Vote.Greed;
        }

        // Called only after a single use attempt, on a newer sample of the same
        // character and job. The box disappearing alone does not prove success.
        internal static bool ConfirmedOpen(Decision before, ulong owner, uint job,
            Func<uint,int?> owned, Func<uint,int?> bag) =>
            before.Action == Step.Open && owner != 0 && owner == before.Owner && job == before.Job &&
            before.Item != 0 && before.Item == Gear(before.Box, job) &&
            bag(before.Box) == 0 && owned(before.Item) is > 0;
    }

        // One player's already-validated scan. No inventory operations or changes to the game.
    internal static class Rewards
    {
        internal const int DoneFlag = 512, PendingFlag = 1024;
        internal enum IdolState { Ignored, Met, Unknown, Missing }
        internal enum PartyState { Wait, Continue, Complete, Pending }

        internal sealed record Result(IdolState Idols, bool Complete, bool WantsRun,
            bool CanReady, int? ExchangeCost, string Reason)
        {
            // Only ready participants publish these bits. A done or pending player may assist a runner.
            internal int Flags => Complete ? DoneFlag : CanReady && !WantsRun ? PendingFlag : 0;
        }

        // CN SpecialShop 1770065 and 1770511..1770517. Estimate for missing pieces at this scan.
        // An unopened coffer and the currency balance never count as ownership of its contents.
        internal static int? Cost(BozjaLoot.Decision gear)
        {
            if (gear.Owner == 0 || gear.Unknown != 0 || gear.Need.Length != 5) return null;
            int price = 0, count = 0;
            for (int i = 0; i < 5; ++i)
            {
                int n = gear.Need[i];
                if (n > BozjaLoot.Jobs.Length) return null;
                count += n;
                price += n * (i is 1 or 3 ? 5 : 3);
            }
            return count == gear.Missing ? price : null;
        }

        internal static Result Evaluate(BozjaLoot.Decision gear, int minIdols = 0, bool idolCountComplete = true,
            bool goalsVerified = true, bool allowAssist = false)
        {
            int? cost = Cost(gear);
            if (minIdols < 0)
                return new(IdolState.Unknown, false, false, false, cost, "收集目标无效，请检查设置");

            // A positive partial count is a lower bound. It can prove success but cannot prove a deficit.
            IdolState idols = minIdols == 0 ? IdolState.Ignored :
                gear.Idols >= minIdols ? IdolState.Met :
                gear.Idols is null or < 0 || !idolCountComplete ? IdolState.Unknown : IdolState.Missing;

            bool gearDone = gear.Action == BozjaLoot.Step.Complete && cost == 0;
            bool gearFarm = gear.Action == BozjaLoot.Step.Farm && cost > 0;
            bool deferred = allowAssist && cost > 0 &&
                gear.Action is BozjaLoot.Step.NoJob or BozjaLoot.Step.Retrieve or BozjaLoot.Step.ArmoryFull;
            bool canReady = gearDone || gearFarm || deferred;
            bool observedDone = gearDone &&
                idols is IdolState.Ignored or IdolState.Met;
            bool complete = observedDone && goalsVerified;
            bool wantsRun = canReady && (gearFarm || idols == IdolState.Missing);

            var notes = new System.Collections.Generic.List<string>(3);
            if (!canReady || deferred) notes.Add(gear.Action switch
            {
                BozjaLoot.Step.NoJob => "尚有缺件，核对职业、主手及已有装备箱，不要求预存套装",
                BozjaLoot.Step.Retrieve => "请先取回其他位置的装备箱",
                BozjaLoot.Step.ArmoryFull => "对应部位的兵装库已满",
                BozjaLoot.Step.Full => "背包空位不足",
                BozjaLoot.Step.Open or BozjaLoot.Step.Switch => "有可开装备箱，开箱后重新检查",
                _ => "装备或装备箱库存尚未核全"
            });
            else if (gearFarm) notes.Add($"装备缺 {gear.Missing} 件");
            if (idols == IdolState.Unknown) notes.Add("雕像数量待核");
            if (idols == IdolState.Missing) notes.Add($"雕像还缺 {minIdols - gear.Idols} 枚");
            if (deferred && !wantsRun) notes.Add($"尚缺 {gear.Missing} 件，暂时协助队友");
            if (complete) notes.Add("本人收集目标已达成");
            else if (observedDone) notes.Add("已查范围内目标均有记录，部分数量仅有缓存，仍待实物核对");
            return new(idols, complete, wantsRun, canReady, cost, string.Join("，", notes));
        }

        // Apply only to a full roster after validating identity, freshness, round and phase.
        internal static PartyState TeamStatus(System.Collections.Generic.IEnumerable<(bool WantsRun, int Flags)> rows)
        {
            int count = 0;
            bool run = false, pending = false;
            foreach (var row in rows)
            {
                ++count;
                int status = row.Flags & (DoneFlag | PendingFlag);
                if (row.WantsRun && status == 0) run = true;
                else if (!row.WantsRun && status == PendingFlag) pending = true;
                else if (row.WantsRun || status != DoneFlag) return PartyState.Wait;
            }
            if (count is < 2 or > 8) return PartyState.Wait;
            return run ? PartyState.Continue : pending ? PartyState.Pending : PartyState.Complete;
        }
    }

#if !BOZJA_CHECKS || BOZJA_INVENTORY_CHECKS
    // One scan is bound to one player and one Omni generation. Nothing here holds a game pointer.
    private sealed class InventoryNotReady(bool live) : InvalidOperationException(
        live ? "Omni 背包扫描尚未就绪" : "Omni 库存快照尚未就绪");
    internal readonly record struct WeaponSlot(int Container, int Slot, uint Id, uint Encoded);
    internal readonly record struct WeaponPlan(uint Job, uint BaseJob, WeaponSlot Main, WeaponSlot Stone);
    // One snapshot immediately before a temporary main-hand change, one before use.
    // Each key is value-only. No inventory pointers or cross-run exceptions are kept.
    internal sealed record ArmorRoom(uint Saved, string Worn, string[] Shelf)
    {
        internal bool Parked(ArmorRoom? now)
        {
            if (now==null || Saved==0 || Saved!=now.Saved || Worn.Length==0 || now.Worn.Length!=0 ||
                Shelf.Length!=35 || now.Shelf.Length!=35) return false;
            int filled=0;
            for(int i=0;i<Shelf.Length;i++)
            {
                if (Shelf[i].Length==0)
                {
                    if (now.Shelf[i]!=Worn) return false;
                    ++filled;
                }
                else if(Shelf[i]==Worn || Shelf[i]!=now.Shelf[i]) return false;
            }
            return filled==1;
        }
    }

    internal sealed class InventoryView(ulong character)
    {
        internal ulong Character { get; } = character;
        internal long ReadStarted { get; } = InventoryPort.Now;
        internal bool FullReview => SnapshotAt.Length!=0 && rawLive.Count==InventoryProbe.All.Length-2;
        internal uint Job;
        internal int Set = -1, BagFree;
        internal bool? CardUnlocked;
        internal bool CountComplete(uint id) => Host.Length>0 && rawLive.ContainsKey(id) && !partial.Contains(id);
        internal string Host = "";
        internal long Revision = -1;
        // A row that starts a new generation invalidates this sample, but its
        // generation still constrains the next attempt for this owner and host.
        internal long HighestRevision { get; private set; } = -1;
        internal bool Complete { get; private set; }
        internal bool ObservedScope { get; set; }
        internal int TargetJobsMask { get; set; }
        internal int? DisplayCount(uint id) => ObservedScope ? Observed(id) : Total(id);
        internal readonly int[] Free = [-1, -1, -1, -1, -1];
        internal readonly Dictionary<uint, int> Sets = new(), Bag = new(), Live = new(), Slots = new();
        internal readonly Dictionary<int, string> GearSignatures = new();
        internal readonly Dictionary<uint, WeaponPlan> Weapons = new();
        internal readonly Dictionary<uint, string> WeaponIssues = new();
        internal bool WeaponScan;
        // Distinguish delayed evidence from a verified missing main hand or locked job.
        internal readonly HashSet<uint> PendingWeapons = new();
        internal bool NeedsWeaponRetry => PendingWeapons.Any(job => job != Job &&
            BozjaLoot.Boxes.Any(box => Observed(BozjaLoot.Gear(box,job)) == 0));
        internal string OriginIssue = "";
        internal readonly Dictionary<uint,string> SetIssues = new();
        // One transient projection of the current character's Omni query. Live bag
        // slots below serve as execution checks only, never a second stock source.
        private readonly Dictionary<uint,int> stored=new(), rawLive=new(), omniBag=new(), onRetainer=new();
        private readonly Dictionary<uint,string> places=new();
        private readonly HashSet<uint> partial=new(), dresserSets=new();
        private readonly HashSet<string> captured=new(StringComparer.Ordinal), hits=new(StringComparer.Ordinal);
        private readonly Dictionary<string,DateTimeOffset> latestSource=new(StringComparer.Ordinal);
        private sealed class Employee
        {
            internal string Name="";
            internal bool Conflict;
            internal DateTimeOffset At;
            internal int Pages;
            internal bool Equipped;
            internal int Matches;
        }
        private readonly Dictionary<ulong,Employee> employees=new();
        private readonly List<(uint Item,ulong Holder,string Detail)> anonymous=new();
        internal string SnapshotAt { get; private set; } = "";
        internal string FieldSummary { get; private set; } = "";
        internal string[] ScopeRows { get; private set; } = [];
        internal uint[] Found { get; private set; } = [];
        // Position rows only. A dresser outfit cannot establish ownership of its pieces.
        internal (uint Item,uint Job)[] FoundOutfits { get; private set; } = [];
        internal string SourceNote { get; private set; } = "";
        internal int StrictMissing { get; private set; }
        internal int RangeMissing { get; private set; }
        internal int StrictUnknown { get; private set; }
        internal int RangeUnknown => StrictUnknown - RangeMissing;
        internal string ScopeLabel => "Omni";
        internal int RetainerCount(uint id)=>onRetainer.GetValueOrDefault(id);
        // The session owns this boundary. Opening another bag, a newer query or another
        // item's timestamp cannot turn an old cache hit into evidence for this piece.
        internal DateTimeOffset SessionStartedUtc { get; set; }
        private readonly Dictionary<uint,DateTimeOffset> cacheSamples=new();
        private readonly List<(uint Item,string Area,ulong Holder)> cachedGear=new();
        private string EmployeeLabel(ulong id)
        {
            if(!employees.TryGetValue(id,out var person))return "雇员";
            if(person.Name.Length!=0)return $"雇员「{person.Name}」";
            return $"雇员 {employees.Keys.Count(other=>other<id)+1}";
        }

        // Debug only. List actual item identifiers, never player IDs or retainer names.
        internal string CoverageDebug()
        {
            string Ids(IEnumerable<uint> group)=>string.Join(",",group.Order());
            return $"Omni 未覆盖=[{Ids(partial)}] 单件为零未确认=[{Ids(rawLive.Keys.Where(x=>x is >=30142 and <=30226 && Observed(x)==0 && Total(x)==null))}]"+
                $" 套装记录=[{Ids(dresserSets)}] 需更新=[{Ids(Found.Where(NeedsRefresh))}]";
        }
        internal string RefreshStores(int mask)
        {
            var stores=new HashSet<string>();
            foreach(var (id,area,holder) in cachedGear)
            {
                if(!BozjaLoot.TargetsGear(mask,id) || !NeedsRefresh(id))continue;
                stores.Add(area=="雇员"?EmployeeLabel(holder):area);
            }
            return string.Join("、",stores.Order());
        }
        internal bool NeedsRefresh(uint id)=>id is >=30142 and <=30226 &&
            rawLive.GetValueOrDefault(id)==0 && stored.GetValueOrDefault(id)>0 &&
            (SessionStartedUtc==default || cacheSamples.GetValueOrDefault(id)<SessionStartedUtc);
        internal int StaleGear(int mask)
        {
            int count=0;
            foreach(uint id in Found)
                if(BozjaLoot.TargetsGear(mask,id) && NeedsRefresh(id))++count;
            return count;
        }
        internal bool VerifiedOwned(uint id)=>id is >=30142 and <=30226 && Total(id)>0 && !NeedsRefresh(id);
        internal bool ProvenAbsent(uint id)=>id is >=30142 and <=30226 && Host.Length!=0 && Revision>=0 &&
            SnapshotAt.Length!=0 && Total(id)==0 && rawLive.ContainsKey(50573u+(id-30142)/5);
        // Only the four regular bags can fund a purchase. A remote count can
        // protect a gear item from duplication, never pay for one.
        internal bool CarriesIdols(int price,int keep)=>price>0 && keep>=0 &&
            BagCount(BozjaLoot.Idol) is int have && have==Live.GetValueOrDefault(BozjaLoot.Idol) &&
            have>=keep && have-keep>=price;
        internal bool GoalsVerified(int idols)=>Host.Length!=0 && Revision>=0 && SnapshotAt.Length!=0 &&
            StaleGear(TargetJobsMask)==0 && (idols==0 || BagCount(BozjaLoot.Idol)>=idols);
        internal BozjaLoot.OpeningOrder? Prepared { get; private set; }
        internal void Seal(long round,long sequence)
        {
            Prepared=null;
            if(round<=0 || sequence<=0 || Host.Length==0 || StrictUnknown!=0)return;
            // Only job order is a hint. All stock is queried again after the duty.
            byte[] masks=new byte[BozjaLoot.Jobs.Length];
            for(int j=0;j<BozjaLoot.Jobs.Length;j++)
            {
                uint job=BozjaLoot.Jobs[j];
                if(!BozjaLoot.TargetsJob(TargetJobsMask,job) || !CanSwitch(job))continue;
                for(int i=0;i<BozjaLoot.Boxes.Length;i++)
                {
                    uint item=BozjaLoot.Gear(BozjaLoot.Boxes[i],job);
                    if(DisplayCount(item)==0 && FreeArmory(item)>0)masks[j]|=(byte)(1<<i);
                }
            }
            Prepared=new BozjaLoot.OpeningOrder(Character,Job,masks);
        }
        internal string ScopeNote(uint id)
        {
            if(DresserSetOnly(id))return "Omni 只有整套收纳记录，无法判断单件。";
            if(NeedsRefresh(id))
                return "仅有旧记录或采集时间不明。请重新打开对应仓库，再核对库存。";
            if(!partial.Contains(id))return "";
            return Observed(id)>0 ? "已查到的数量是下限，其他位置可能还有。" :
                "Omni 未确认覆盖所有容器，暂不判为缺件。";
        }
        internal bool DresserSetOnly(uint id)=>id is >=30142 and <=30226 &&
            dresserSets.Contains(50573u+(id-30142)/5) && rawLive.GetValueOrDefault(id)==0 && stored.GetValueOrDefault(id)==0;
        internal int? BagCount(uint id)=>rawLive.ContainsKey(id)?omniBag.GetValueOrDefault(id):null;
        internal int FreeArmory(uint item)=>item is >=30142 and <=30226 ? Free[(item-30142)%5] : -1;
        internal int? Total(uint id)=>Observed(id) is int n && (n>0 || CountComplete(id) &&
            (id is <30142 or >30226 || CountComplete(50573u+(id-30142)/5))) ? n : null;
        internal int? Observed(uint id)
        {
            if(!rawLive.TryGetValue(id,out int count) || DresserSetOnly(id))return null;
            return checked(count+stored.GetValueOrDefault(id));
        }
        internal bool CanSwitch(uint job) => job == Job ? Array.IndexOf(BozjaLoot.Jobs, job) >= 0 :
            GearSignatures.ContainsKey(Set) && (WeaponScan ? Weapons.ContainsKey(job) : Sets.ContainsKey(job));
        internal string Locations(uint id)=>places.TryGetValue(id,out var where) ? where :
            Total(id)==0 ? "未持有" : "请核对 Omni 库存";
        private void Record(uint id,string text)=>places[id]=places.TryGetValue(id,out var prior)?prior+"、"+text:text;
        internal void LiveSlot(uint id, int page, int index, int qty, bool usable)
        {
            Live[id]=checked(Live.GetValueOrDefault(id)+qty);
            if(page>=4)return;
            Bag[id]=checked(Bag.GetValueOrDefault(id)+qty);
            if(usable && qty==1)Slots[id]=page*35+index;
        }

        private static string Text(JsonElement row,string key)=>
            row.TryGetProperty(key,out var value) && value.ValueKind==JsonValueKind.String?value.GetString()?.Trim()??"":"";
        private static int Integer(JsonElement row,string key)=>row.TryGetProperty(key,out var v) &&
            int.TryParse(v.ToString(),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out int i)?i:-1;
        private static DateTimeOffset Sample(JsonElement row)=>row.TryGetProperty("sampledAtUTC",out var v) &&
            v.ValueKind==JsonValueKind.String && v.TryGetDateTimeOffset(out var at)?at:default;
        private static string Area(string location)=>location switch
        {
            "Retainer"=>"雇员","Saddlebag"=>"鞍囊","GlamourDresser"=>"投影台","Armoire"=>"收藏柜",_=>""
        };
        private static int Page(string name,int code,bool retainer)
        {
            if(retainer && code is >=10000 and <=10006)return code-9999;
            if(!retainer && code is >=0 and <=3)return code+1;
            return name.Length!=0 && name[^1]>='1' && name[^1]<=(retainer?'7':'4') ? name[^1]-'0' : 0;
        }
        private void Notice(string area,DateTimeOffset when)
        {
            if(area.Length==0)return;
            captured.Add(area);
            if(when>latestSource.GetValueOrDefault(area))latestSource[area]=when;
        }
        private void NoteEmployee(JsonElement row,int count)
        {
            if(!row.TryGetProperty("holderID",out var raw) || !ulong.TryParse(raw.ToString(),out ulong id) || id==0)return;
            if(!employees.TryGetValue(id,out var value))employees[id]=value=new();
            string name=Text(row,"holderName");
            if(name.Length!=0 && !name.Any(char.IsControl) && !value.Conflict)
            {
                if(value.Name.Length==0)value.Name=name;
                else if(value.Name!=name){value.Name="";value.Conflict=true;}
            }
            int code=Integer(row,"containerID");
            string type=Text(row,"containerType");
            int page=Page(type,code,true);
            if(page!=0)value.Pages|=1<<(page-1);
            if(code==11000 || type=="RetainerEquippedItems")value.Equipped=true;
            var at=Sample(row);
            if(at>value.At)value.At=at;
            value.Matches=checked(value.Matches+count);
        }
        private void ReadSources(JsonElement who)
        {
            if(who.ValueKind!=JsonValueKind.Object)return;
            if(who.TryGetProperty("capturedLocations",out var sites) && sites.ValueKind==JsonValueKind.Array)
                foreach(var site in sites.EnumerateArray())
                    if(site.ValueKind==JsonValueKind.String)Notice(Area(site.GetString()??""),default);
            if(!who.TryGetProperty("sources",out var rows) || rows.ValueKind!=JsonValueKind.Array)return;
            foreach(var row in rows.EnumerateArray())
            {
                if(row.ValueKind!=JsonValueKind.Object)continue;
                string location=Text(row,"location");
                Notice(Area(location),Sample(row));
                if(location=="Retainer")NoteEmployee(row,0);
            }
        }
        private static string Age(DateTimeOffset at)=>at==default?"":$" {at.ToLocalTime():MM-dd HH:mm}";
        private string Coverage(string area)
        {
            if(!captured.Contains(area))return area+(Complete?" · 未见相关物品":" · Omni 暂无记录");
            return area+" · 已有采集记录"+Age(latestSource.GetValueOrDefault(area))+
                (hits.Contains(area)?"，查到相关物品":"，未见相关物品");
        }
        private string[] Describe()
        {
            var lines=new List<string>{"背包、兵装库、身上 · Omni 实时查询"};
            if(employees.Count==0)lines.Add(Coverage("雇员"));
            else
            {
                lines.Add($"雇员 · {employees.Count} 人");
                int n=0;
                foreach(var entry in employees.OrderBy(a=>a.Key))
                {
                    var value=entry.Value;
                    ++n;
                    string name=value.Name=="" ? $"雇员 {n}" : value.Name;
                    int pages=System.Numerics.BitOperations.PopCount((uint)value.Pages);
                    string areas=(pages>0?$"  背包 {pages}/7 页":"")+(value.Equipped?"  身上":"");
                    lines.Add($"　{name}{areas}"+(value.At==default?"":"  最近记录"+Age(value.At))+(value.Matches>0?$"  相关物品 ×{value.Matches}":""));
                }
            }
            lines.Add(Coverage("鞍囊"));lines.Add(Coverage("投影台"));lines.Add(Coverage("收藏柜"));
            return lines.ToArray();
        }
        private static string Detail(JsonElement row,string loc,int quantity)
        {
            int code=Integer(row,"containerID"),slot=Integer(row,"slotIndex");
            string type=Text(row,"containerType");
            string area=loc switch
            {
                "Inventory"=>"背包","Equipped"=>"身上","Armory"=>"兵装库",_=>Area(loc)
            };
            // Combine pages after the scan. A later row can supply or contradict the name.
            if(loc=="Retainer" && (!row.TryGetProperty("holderID",out var key) ||
                !ulong.TryParse(key.ToString(),out var holder) || holder==0) &&
                Text(row,"holderName") is { Length:>0 } name && !name.Any(char.IsControl))area+="「"+name+"」";
            if(loc=="Retainer" && (type=="RetainerEquippedItems" || code==11000))area+=" 身上";
            else if(loc is "Inventory" or "Retainer")
            {
                int page=Page(type,code,loc=="Retainer");
                if(page>0)area+=loc=="Inventory"?page.ToString():$" 第{page}页";
            }
            else if(loc=="Armory")area+=type switch
            {
                "ArmoryHead"=>"·头部","ArmoryBody"=>"·身体","ArmoryHands"=>"·手部",
                "ArmoryLegs"=>"·腿部","ArmoryFeets" or "ArmoryFeet"=>"·脚部",_=>""
            };
            if(slot is >=0 and <65535)area+=$" 第{slot+1}格";
            if(Text(row,"source")!="cache")return $"{area} ×{quantity}";
            var at=Sample(row);
            return $"{area} ×{quantity}（Omni"+(at==default?" 采集时间未知":Age(at))+"）";
        }
        internal static ulong Number(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Number) return node.GetUInt64();
            return ulong.Parse(node.GetString()!, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture);
        }
        internal static void Require(bool valid, string reason)
        {
            if (!valid) throw new InvalidOperationException(reason);
        }
        internal void Accept(JsonElement root, uint item)
        {
            Require(Number(root.GetProperty("schemaVersion")) == 1 && root.GetProperty("available").GetBoolean() &&
                (!root.TryGetProperty("error", out var err) || err.ValueKind == JsonValueKind.Null), "Omni 接口不可用");
            if (item == 0)
            {
                string host = root.GetProperty("instanceID").GetString() ?? "";
                Require(root.GetProperty("canExecute").GetBoolean(), "Omni 执行资格未通过，请核对在线验证");
                Require(Character != 0 && Number(root.GetProperty("characterContentID")) == Character,
                    "Omni 当前角色与本机不一致");
                Require(host.Length != 0 && (Host.Length == 0 || host == Host), "Omni 宿主已变化，请重新检查");
                Host = host;
                return;
            }
            bool ready=root.GetProperty("ready").GetBoolean() && root.GetProperty("liveReady").GetBoolean();
            if(!ready)throw new InventoryNotReady(root.TryGetProperty("liveReady",out var ok) && ok.ValueKind==JsonValueKind.False);
            Require(root.TryGetProperty("itemID",out var actual) && Number(actual)==item,"库存物品不符");
            Require(!root.TryGetProperty("includeCached",out var include) || include.ValueKind==JsonValueKind.True,"Omni 未包含仓库");
            Require(root.TryGetProperty("character",out var who),"库存缺少角色");
            if(who.ValueKind==JsonValueKind.Object)
            {
                Require((who.TryGetProperty("contentID",out var cid) || who.TryGetProperty("characterContentID",out cid)) &&
                    Number(cid)==Character && (!who.TryGetProperty("isCurrentCharacter",out var current) || current.ValueKind==JsonValueKind.True) &&
                    (!who.TryGetProperty("liveReady",out var liveReady) || liveReady.ValueKind==JsonValueKind.True),"库存角色不符");
            }
            else Require(Number(who)==Character,"库存角色不符");
            long revision=checked((long)Number(root.GetProperty("revision")));
            Require(revision>=HighestRevision,"Omni 库存版本回退，请重新核对");
            HighestRevision=revision;
            Require(Revision<0 || Revision==revision,"扫描期间库存变化，请重新检查");
            if(Revision<0)ReadSources(who);
            Revision=revision;
            if(!root.TryGetProperty("complete",out var complete) || complete.ValueKind!=JsonValueKind.True)partial.Add(item);
            int local=0,cache=0,all=0;
            foreach(var row in root.GetProperty("items").EnumerateArray())
            {
                string loc=Text(row,"location");
                int quantity=checked((int)Number(row.GetProperty("quantity")));
                Require(quantity>0,"库存数量无效");
                all=checked(all+quantity);
                if(loc is "FreeCompanyChest" or "HousingStoreroom" or "Gearset" or "RetainerMarket")continue;
                Require(Number(row.GetProperty("ownerContentID"))==Character,"库存归属不符");
                bool live=loc is "Inventory" or "Armory" or "Equipped";
                Require(Text(row,"source")== (live?"live":"cache"),"库存来源不符");
                if(live)
                {
                    local=checked(local+quantity);
                    if(loc=="Inventory")omniBag[item]=checked(omniBag.GetValueOrDefault(item)+quantity);
                }
                else
                {
                    string area=Area(loc);
                    Require(area.Length>0,"库存位置未识别");
                    cache=checked(cache+quantity);
                    var sampled=Sample(row);
                    Notice(area,sampled);hits.Add(area);
                    if(item is >=30142 and <=30226)
                    {
                        if(sampled>cacheSamples.GetValueOrDefault(item) && sampled<=DateTimeOffset.UtcNow)
                            cacheSamples[item]=sampled;
                        ulong heldBy=0;
                        if(loc=="Retainer" && row.TryGetProperty("holderID",out var whoHeld))
                            ulong.TryParse(whoHeld.ToString(),out heldBy);
                        cachedGear.Add((item,area,heldBy));
                    }
                    if(loc=="Retainer")
                    {
                        onRetainer[item]=checked(onRetainer.GetValueOrDefault(item)+quantity);
                        NoteEmployee(row,quantity);
                    }
                    if(loc=="GlamourDresser" && item is >=50573 and <=50589)dresserSets.Add(item);
                }
                string detail=Detail(row,loc,quantity);
                if(loc=="Retainer" &&
                   row.TryGetProperty("holderID",out var key) && ulong.TryParse(key.ToString(),out var holder) && holder!=0)
                    anonymous.Add((item,holder,detail));
                else Record(item,detail);
            }
            Require(Number(root.GetProperty("observedTotal"))==(ulong)all,"库存来源总数不符");
            rawLive.Add(item,local);
            stored[item]=cache;
        }

        internal void Finish()
        {
            Require(Character!=0 && Host.Length!=0 && Revision>=0,"Omni 库存未就绪");
            Require(BagFree is >=0 and <=140 && Job!=0,"背包或职业未就绪");
            Complete=partial.Count==0;
            foreach(var row in anonymous)
            {
                string detail=row.Detail;
                detail=EmployeeLabel(row.Holder)+detail[2..];
                Record(row.Item,detail);
            }
            anonymous.Clear();
            StrictMissing=RangeMissing=0;
            StrictUnknown=BozjaLoot.TotalGear;
            foreach(var (id,count) in rawLive)
            {
                Require(count==Live.GetValueOrDefault(id),"Omni 与当前角色背包不符");
                if(id is >=30137 and <=30141 || id==BozjaLoot.Idol)
                    Require(BagCount(id)==Bag.GetValueOrDefault(id),"Omni 与当前角色背包不符");
                if(id is <30142 or >30226)continue;
                var total=Total(id);
                if(total==null){if(Observed(id)==0)++RangeMissing;continue;}
                --StrictUnknown;
                if(total==0)++StrictMissing;
            }
            Found=rawLive.Keys.Where(id=>(id is >=30137 and <=30227 || id==BozjaLoot.Card) && Total(id)>0)
                .OrderBy(id=>id).ToArray();
            FoundOutfits=rawLive.Keys.Where(id=>id is >=50573 and <=50589 && Observed(id)>0)
                .Order().Select(id=>(id,BozjaLoot.Jobs[id-50573])).ToArray();
            SnapshotAt=DateTimeOffset.Now.ToString("HH:mm:ss");
            ScopeRows=Describe();
            SourceNote=Complete?"Omni 已确认查询范围。":"Omni 未确认全部仓库。";
            if(dresserSets.Count>0)SourceNote+=" 整套记录不能证明各部位齐全。";
            FieldSummary=$"Omni revision={Revision} complete={Complete} 查询={rawLive.Count} 雇员={employees.Count} 覆盖={string.Join("/",captured.Order())}";
        }
    }

    internal sealed class InventoryProbe
    {
        internal bool Running => current != null;
        internal bool Retryable { get; private set; }
        internal InventoryView? Result { get; private set; }
        internal string Error { get; private set; } = "";
        private InventoryView? current;
        private Task<string>? request;
        private uint[] ids = [];
        private int index, refreshes;
        private long deadline, settleAt, revisionFloor;
        private int retryLimit;
        private string? pinnedHost;
        private ulong scanOwner;
        // A cancelled scan never yields stock. Keep only its same-character,
        // same-instance revision bound until a new scan begins.
        internal long HighestFor(ulong actor,string host) =>
            actor==scanOwner && host==pinnedHost ? revisionFloor : -1;
        internal static readonly uint[] All = BuildList();
        private static uint[] BuildList()
        {
            var ids = new List<uint> { 0, BozjaLoot.Card };
            for (uint id = 30137; id <= 30227; ++id) ids.Add(id);
            for (uint id = 50573; id <= 50589; ++id) ids.Add(id);
            ids.Add(0);
            return ids.ToArray();
        }

        // Always query Omni again. Only the receipt and authorization survive.
        private Func<InventoryView,bool>? openingCheck;

        internal void BeginAfterOpen(InventoryView source,bool observed,uint job,int set,
            IReadOnlyDictionary<uint,uint> credited,Func<bool> unchanged,long minimumRevision=0)
        {
            if(Running)return;
            var wins=credited.ToArray();
            bool valid=wins.Length is >=1 and <=5 && source.ObservedScope==observed &&
                wins.All(x=>x.Value is >=30142 and <=30226 && x.Key==30137+(x.Value-30142)%5 &&
                    source.BagCount(x.Key)==1 && source.Slots.ContainsKey(x.Key) && source.DisplayCount(x.Value)==0);
            Start(source.Character,All);
            if(!Running)return;
            pinnedHost=source.Host;
            revisionFloor=Math.Max(source.Revision,minimumRevision);
            openingCheck=v=>valid && v.Character==source.Character && v.Host==source.Host &&
                v.Revision>=Math.Max(source.Revision,minimumRevision) && v.Job==job && v.Set==set && unchanged() &&
                wins.All(x=>v.BagCount(x.Key)==0 && v.Live.GetValueOrDefault(x.Value)==1);
        }

        internal void BeginAfterDuty(ulong owner,InventoryView source,long round,long sequence,bool observed)
        {
            if(Running)return;
            Begin(owner);
            if(Running && source.Character==owner && source.Host.Length>0)
            {
                pinnedHost=source.Host;
                revisionFloor=source.Revision;
            }
        }
        internal void Begin(ulong owner) => Start(owner, All);
        internal void Preview(ulong owner) => Start(owner, All, 2);
        internal void Check(ulong owner, uint box, uint item) =>
            Start(owner, [0, box, item, 50573 + (item - 30142) / 5, 0]);
        private void Start(ulong owner, uint[] items, int retries=3)
        {
            if (Running) return;
            Retryable = false;
            Result = null;
            Error = "";
            if (owner == 0) { Error = "未取得当前角色"; return; }
            scanOwner=owner;
            current = new(owner);
            ids = items;
            index = refreshes = 0;
            pinnedHost=null;openingCheck=null;
            retryLimit=retries;revisionFloor=-1;
            settleAt=0;
            deadline = InventoryPort.Now + 60_000;
        }

        internal void Cancel()
        {
            Retryable = false;
            if (Running) Error = "扫描已取消";
            openingCheck=null;
            current = null;
            Result = null;
            request = null;
        }

        private bool RetrySnapshot(InventoryView sample)
        {
            if (pinnedHost==null || request!=null || refreshes>=retryLimit || InventoryPort.Now+1800>=deadline)
                return false;
            // A retry is another read of the same inventory, never a new authorization.
            current=new InventoryView(sample.Character);
            settleAt=InventoryPort.Now+600*(++refreshes);
            index=0;
            return true;
        }

        // Drain already-completed reads under a small time budget. At most one
        // outstanding Omni task. Recheck the owner and host at the normal barriers.
        internal void Tick()
        {
            if(current==null)return;
            long start=System.Diagnostics.Stopwatch.GetTimestamp();
            for(int i=0;i<5;++i)
            {
                int last=index;
                var view=current;
                AdvanceQuery();
                // Keep access gates and the last pre-use check on distinct frames, so
                // stop, logout and revocation can still cancel before a gear action.
                if(last==0 || ids.Length<=5 || index+1==ids.Length ||
                   request!=null || current==null || !ReferenceEquals(current,view) ||
                   index<=last || System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds>=1.25)break;
            }
        }
        private void AdvanceQuery()
        {
            if (current == null) return;
            try
            {
                InventoryView.Require(InventoryPort.Same(current.Character), "角色或场景已变化");
                InventoryView.Require(InventoryPort.Now < deadline, "Omni 库存查询超时");
                if (InventoryPort.Now < settleAt) return;
                // Never wait on a pending IPC task on the framework thread.
                uint id = ids[index];
                request ??= InventoryPort.Query(current.Character, id);
                if (!request.IsCompleted) return;
                var done = request;
                request = null;
                using var parsed = JsonDocument.Parse(done.GetAwaiter().GetResult());
                current.Accept(parsed.RootElement, id);
                if (id==0)
                {
                    pinnedHost??=current.Host;
                    InventoryView.Require(pinnedHost==current.Host,"Omni 宿主已变化，请重新检查");
                }
                else
                {
                    InventoryView.Require(current.Revision>=revisionFloor,"Omni 库存版本回退，请重新核对");
                    revisionFloor=current.Revision;
                }
                if (++index != ids.Length) return;
                InventoryPort.Read(current);
                current.Finish();
                // Only full/validated post-duty results choose a job. A coffer recheck must never
                // wait on other jobs. Retain the original host and 60 s deadline.
                if (ids == All && current.NeedsWeaponRetry && RetrySnapshot(current)) return;
                if(openingCheck!=null)InventoryView.Require(openingCheck(current),
                    "开箱后的实物、职业、原装备或许可已变化，已停止");
                openingCheck=null;
                Result = current;
                current = null;
            }
            catch (Exception ex)
            {
                if(current is { } discarded && discarded.Host==pinnedHost)
                    revisionFloor=Math.Max(revisionFloor,discarded.HighestRevision);
                if (current is { } sample && ex is InvalidOperationException &&
                    (ex is InventoryNotReady || ex.Message is ("扫描期间库存变化，请重新检查" or "Omni 与当前角色背包不符" or "物品正在移动")) &&
                    RetrySnapshot(sample)) return;
                bool retry = openingCheck==null && current?.Host.Length > 0 && ex is InventoryNotReady;
                Cancel();
                Retryable = retry;
                Error = ex is InvalidOperationException ? ex.Message : $"Omni 库存查询失败（{ex.GetType().Name}）";
            }
        }
    }

#if !BOZJA_CHECKS
    private static class InventoryPort
    {
        private static readonly BzInv[] Containers =
        [
            BzInv.Inventory1, BzInv.Inventory2, BzInv.Inventory3, BzInv.Inventory4,
            BzInv.ArmoryHead, BzInv.ArmoryBody, BzInv.ArmoryHands, BzInv.ArmoryLegs, BzInv.ArmoryFeets,
            BzInv.EquippedItems
        ];

        internal static long Now => Environment.TickCount64;
        internal static bool Same(ulong owner) => owner != 0 && DalamudServices.Framework.IsInFrameworkUpdateThread &&
            !DalamudServices.IsUnloading && DalamudServices.PlayerState.IsLoaded &&
            DalamudServices.PlayerState.ContentId == owner && DalamudServices.ClientState.TerritoryType > 0 &&
            !DalamudServices.Condition[ConditionFlag.BetweenAreas] && !DalamudServices.Condition[ConditionFlag.BetweenAreas51];
        internal static uint Job => DalamudServices.PlayerState.ClassJob.RowId;
        internal static unsafe int Set => BzSets.Instance() == null ? -1 : BzSets.Instance()->CurrentGearsetIndex;

        internal static Task<string> Query(ulong owner, uint id)
        {
            var api = DalamudServices.PluginInterface;
            if (id == 0)
            {
                var gate = api.GetIpcSubscriber<Task<string>>("OmniToolbox.Access.GetStatus");
                InventoryView.Require(gate.HasFunction, "Omni 状态接口未注册");
                return gate.InvokeFunc();
            }
            var item = api.GetIpcSubscriber<uint,string,ulong,bool,Task<string>>("OmniToolbox.Inventory.GetItem");
            InventoryView.Require(item.HasFunction, "Omni 库存接口未注册");
            return item.InvokeFunc(id, "character", owner, true);
        }

        // A separate, explicit command. It never toggles the mount, changes jobs or queues a duty.
        internal static unsafe bool GroundSample(ulong owner, out Vector3 position)
        {
            position = default;
            if (!Same(owner) || DalamudServices.DutyState.IsDutyStarted || DalamudServices.ClientState.IsPvP ||
                DalamudServices.ClientState.TerritoryType == Territory || !GameState.IsTerritoryLoaded) return false;
            var c = DalamudServices.Condition;
            if (!c[ConditionFlag.Mounted] ||
                !c.OnlyAny(ConditionFlag.Mounted,ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance) ||
                (c[ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance] && !LocalPlayerState.IsInCrossRealmParty))
                return false;
            var p = DalamudServices.ObjectTable.LocalPlayer;
            var actions = BzGame.ActionManager.Instance();
            if (p == null || !p.IsValid() || !p.IsMounted || !p.IsTargetable || p.IsDead || p.IsCasting ||
                LocalPlayerState.Instance().IsMoving || actions == null || actions->AnimationLock > 0) return false;
            var ctx = BzContext.Instance();
            var yes = DalamudServices.GameGUI.GetAddonByName<FFXIVClientStructs.FFXIV.Client.UI.AddonSelectYesno>("SelectYesno");
            if (ctx == null || ctx->IsAgentActive() || ctx->BlockingAddonId != 0 || (yes != null && yes->IsVisible)) return false;
            position = p.Position;
            return float.IsFinite(position.LengthSquared());
        }
        internal static void Dismount() =>
            OmenTools.Interop.Game.ExecuteCommand.Implementations.MountCommand.Dismount(enqueue: false);

        internal static bool Ready(ulong owner) => Blocked(owner).Length == 0;

        internal static string DescribeReady(ulong owner)
        {
            string issue = Blocked(owner);
            string flags = string.Join(",", DalamudServices.Condition.AsReadOnlySet().Select(x => (int)x));
            return $"角色检查={(issue.Length == 0 ? "空闲" : issue)} 状态={flags}";
        }

        internal static unsafe string Blocked(ulong owner)
        {
            if (!Same(owner)) return "角色或场景变化";
            if (DalamudServices.ClientState.IsPvP) return "对战区域";
            if (DalamudServices.ClientState.TerritoryType == Territory ||
                DalamudServices.DutyState.IsDutyStarted) return "仍在副本中";
            var condition = DalamudServices.Condition;
            var normal = ConditionFlag.NormalConditions;
            var world = ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance;
            bool flagged = condition[world];
            bool verified = flagged && LocalPlayerState.IsInCrossRealmParty && Game.Party().HasLeader;
            if (!IdleForInventory(condition[normal], flagged, condition.OnlyAny(normal, world), verified))
                return "角色状态不允许";
            if (DalamudServices.ObjectTable.LocalPlayer is not { IsDead: false, CurrentHp: > 0 }) return "角色未就绪";
            var mgr = BzGame.InventoryManager.Instance();
            var ctx = BzContext.Instance();
            if (mgr == null || ctx == null) return "背包未加载";
            if (ctx->IsAgentActive()) return "物品菜单未关";
            if (ctx->BlockingAddonId != 0) return $"物品操作受限 {ctx->BlockingAddonId}";
            foreach (var op in mgr->PendingOperations) if (!op.IsEmpty) return "物品正在移动";
            var yes = DalamudServices.GameGUI.GetAddonByName<FFXIVClientStructs.FFXIV.Client.UI.AddonSelectYesno>("SelectYesno");
            return yes == null || !yes->IsVisible ? "" : "正在等待确认";
        }

        // Identity includes the saved pieces. A missing main hand or a linked glamour plate
        // can cause a prompt or an unrelated appearance change when equipping.
        internal static unsafe string Signature(int index, uint job, bool worn) =>
            Signature(index,job,worn,out _);
        internal static unsafe string Signature(int index, uint job, bool worn, out string reason)
        {
            reason="套装不可用";
            var mgr = BzSets.Instance();
            if (mgr == null || index is < 0 or >= 100 || !mgr->IsValidGearset(index)) return "";
            var set = mgr->GetGearset(index);
            if (set == null || set->ClassJob != job || job == 0 ||
                (set->Flags & BzSets.GearsetFlag.Exists) == 0) return "";
            if (set->GlamourSetLink != 0) { reason=$"已关联投影模板 {set->GlamourSetLink}";return ""; }
            if ((set->Flags & BzSets.GearsetFlag.MainHandMissing) != 0 || set->Items[0].ItemId == 0)
            { reason="缺少主手武器";return ""; }
            var inv = BzGame.InventoryManager.Instance();
            if (inv == null) return "";
            var equ = inv->GetInventoryContainer(BzInv.EquippedItems);
            if (worn)
            {
                if (Set != index || Job != job) { reason=$"当前套装={Set} 职业={Job}";return ""; }
                if (equ == null || !equ->IsLoaded || equ->Items == null) { reason="穿戴栏未就绪";return ""; }
                if (equ->Size != set->Items.Length) { reason=$"栏位数 {set->Items.Length}/{equ->Size}";return ""; }
            }
            var signature = new System.Text.StringBuilder(256);
            const BzSets.GearsetFlag visibility = BzSets.GearsetFlag.HeadgearVisible |
                BzSets.GearsetFlag.WeaponsVisible | BzSets.GearsetFlag.VisorEnabled;
            signature.Append((byte)(set->Flags & visibility)).Append(';');
            foreach (ushort glasses in set->GlassesIds) signature.Append(glasses).Append(';');
            for (int i = 0; i < set->Items.Length; i++)
            {
                var saved = set->Items[i];
                if ((saved.Flags & BzSets.GearsetItemFlag.ItemMissing) != 0) { reason=$"槽{i} 装备缺失";return ""; }
                if (worn)
                {
                    var slot = equ->Items[i];
                    if (slot.IsSymbolic) { reason=$"槽{i} 链接物品";return ""; }
                    uint encoded = slot.ItemId==0 ? 0u : slot.ItemId +
                        ((slot.Flags & BzGame.InventoryItem.ItemFlags.HighQuality) != 0 ? 1_000_000u : 0u);
                    if (saved.ItemId != encoded)
                    { reason=$"槽{i} 物品 {saved.ItemId}/{encoded}";return ""; }
                    // Compare only occupied slots. Gearset index 5 remains the belt placeholder.
                    if (encoded!=0)
                    {
                        // An unlinked gear set never reapplies a glamour plate. An existing
                        // appearance warning is not an item change. Keep checking gear, HQ and materia.
                        bool appearance=((byte)saved.Flags&0x10)!=0;
                        bool dye=((byte)saved.Flags&0x04)!=0;
                        string? diff=!appearance && saved.GlamourId!=slot.GlamourId ? $"投影 {saved.GlamourId}/{slot.GlamourId}" :
                            !dye && saved.Stain0Id!=slot.Stains[0] ? $"染色1 {saved.Stain0Id}/{slot.Stains[0]}" :
                            !dye && saved.Stain1Id!=slot.Stains[1] ? $"染色2 {saved.Stain1Id}/{slot.Stains[1]}" : null;
                        for (int j=0; diff==null && j<saved.Materia.Length; ++j)
                        {
                            if (saved.Materia[j]!=slot.Materia[j])
                                diff=$"魔晶石{j+1} {saved.Materia[j]}/{slot.Materia[j]}";
                            else if (saved.Materia[j]!=0 && saved.MateriaGrades[j]!=slot.MateriaGrades[j])
                                diff=$"魔晶石{j+1}等级 {saved.MateriaGrades[j]}/{slot.MateriaGrades[j]}";
                        }
                        if (diff!=null) { reason=$"槽{i} {diff} 标记=0x{(byte)saved.Flags:X2}";return ""; }
                    }
                }
                if (saved.ItemId==0) { signature.Append("0;");continue; }
                signature.Append(saved.ItemId).Append('/').Append(saved.GlamourId).Append('/')
                    .Append(saved.Stain0Id).Append('/').Append(saved.Stain1Id).Append(';');
                for (int j = 0; j < saved.Materia.Length; ++j)
                    if (saved.Materia[j] != 0) signature.Append(j).Append(':').Append(saved.Materia[j])
                        .Append(':').Append(saved.MateriaGrades[j]).Append(',');
            }
            reason="";
            return signature.ToString();
        }

        internal static unsafe void Read(InventoryView v, bool countsOnly = false)
        {
            InventoryView.Require(Same(v.Character), "角色已变化");
            var mgr = BzGame.InventoryManager.Instance();
            if (mgr == null) throw new InvalidOperationException("背包未加载");
            foreach (var op in mgr->PendingOperations)
                if (!op.IsEmpty) throw new InvalidOperationException("物品正在移动");
            v.Job = Job;
            v.Set = Set;
            for (int page = 0; page < Containers.Length; ++page)
            {
                var type = Containers[page];
                var c = mgr->GetInventoryContainer(type);
                if (c == null || !c->IsLoaded || c->Items == null || c->Type != type ||
                    (page < 4 ? c->Size != 35 : c->Size is < 1 or > 100))
                    throw new InvalidOperationException("背包或兵装库未加载");
                int free = 0;
                for (int i = 0; i < c->Size; ++i)
                {
                    var item = c->Items[i];
                    if (item.IsSymbolic) continue;
                    if (item.ItemId == 0 && item.Quantity == 0) { free++; continue; }
                    if (item.ItemId == 0 || item.Quantity <= 0)
                        throw new InvalidOperationException("背包槽位正在变化");
                    uint id = item.ItemId;
                    if (id != BozjaLoot.Card && id is < 30137 or > 30227) continue;
                    if (countsOnly)
                    {
                        v.Live[id] = checked(v.Live.GetValueOrDefault(id) + item.Quantity);
                        if (page < 4) v.Bag[id] = checked(v.Bag.GetValueOrDefault(id) + item.Quantity);
                    }
                    else v.LiveSlot(id, page, i, item.Quantity, item.Flags == 0);
                }
                if (page < 4) v.BagFree += free;
                else if (page < 9) v.Free[page - 4] = free;
            }

            if (countsOnly) return;
            try { ReadWeapons(v); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or
                KeyNotFoundException or NotSupportedException or IndexOutOfRangeException or TypeLoadException)
            {
                // A managed sheet failure is not evidence of a missing item or permission to switch.
                v.WeaponScan = true;
                v.Weapons.Clear();
                v.PendingWeapons.UnionWith(BozjaLoot.Jobs);
                foreach (uint j in BozjaLoot.Jobs)
                    v.WeaponIssues[j] = $"主手与水晶待复查（{ex.GetType().Name}）";
            }
            var ui = BzGame.UI.UIState.Instance();
            if (ui != null) v.CardUnlocked = ui->IsTripleTriadCardUnlocked((ushort)BozjaLoot.CardRow);

            string origin = Signature(v.Set, v.Job, true, out var originReason);
            // Current-job use needs no saved set. Never authorize switching without an exact return path.
            if (origin.Length == 0) { v.OriginIssue=originReason;return; }
            v.GearSignatures[v.Set] = origin;
            var gearsets = BzSets.Instance();
            if (gearsets == null) { v.OriginIssue="套装列表未就绪";return; }
            for (int index = 0; index < 100; ++index)
            {
                if (!gearsets->IsValidGearset(index)) continue;
                var set = gearsets->GetGearset(index);
                if (set == null || set->ClassJob == v.Job || Array.IndexOf(BozjaLoot.Jobs, (uint)set->ClassJob) < 0 ||
                    v.Sets.ContainsKey(set->ClassJob)) continue;
                string signature = Signature(index, set->ClassJob, false, out var issue);
                if (signature.Length == 0)
                {
                    if ((set->Flags & BzSets.GearsetFlag.Exists)!=0)
                        v.SetIssues.TryAdd(set->ClassJob,$"套装 {index+1}，{issue}");
                    continue;
                }
                v.SetIssues.Remove(set->ClassJob);
                v.GearSignatures[index] = signature;
                v.Sets.Add(set->ClassJob, index);
            }
        }

        // Read only on the framework thread, once per full inventory snapshot.
        internal static unsafe void ReadWeapons(InventoryView v)
        {
            v.WeaponScan=true;
            v.Weapons.Clear();
            v.WeaponIssues.Clear();
            v.PendingWeapons.Clear();
            void Unavailable(string why)
            {
                v.Weapons.Clear();
                v.PendingWeapons.UnionWith(BozjaLoot.Jobs);
                foreach (uint j in BozjaLoot.Jobs) v.WeaponIssues[j] = why;
            }

            if (!Same(v.Character) || Job != v.Job || v.Job == 0)
            { Unavailable("当前角色或职业已变化"); return; }
            var mgr = BzGame.InventoryManager.Instance();
            var player = BzGame.UI.PlayerState.Instance();
            if (mgr == null || player == null || !player->IsLoaded || BzGame.QuestManager.Instance() == null)
            { Unavailable("背包、等级或任务数据未加载"); return; }
            if (player->ContentId != v.Character || player->CurrentClassJobId != v.Job)
            { Unavailable("角色和职业状态正在同步"); return; }
            foreach (var op in mgr->PendingOperations)
                if (!op.IsEmpty) { Unavailable("物品正在移动"); return; }

            var pvp = BzGame.UI.PvPProfile.Instance();
            byte rank = pvp != null && pvp->IsLoaded ? pvp->GetPvPRank() : (byte)0;
            var mains = new List<(WeaponSlot Slot, Lumina.Excel.Sheets.Item Row)>();
            var stones = new Dictionary<uint, WeaponSlot>();
            uint unknownMain = 0;
            // The equipped stone lives at index 13 even though the belt is no longer used.
            BzInv[] pages = [BzInv.EquippedItems, BzInv.ArmoryMainHand, BzInv.ArmorySoulCrystal,
                             BzInv.Inventory1, BzInv.Inventory2, BzInv.Inventory3, BzInv.Inventory4];
            foreach (var type in pages)
            {
                bool equipped = type == BzInv.EquippedItems;
                bool bag = type is BzInv.Inventory1 or BzInv.Inventory2 or BzInv.Inventory3 or BzInv.Inventory4;
                var c = mgr->GetInventoryContainer(type);
                if (c == null || !c->IsLoaded || c->Type != type || c->Items == null ||
                    c->Size is < 1 or > 100 || (bag && c->Size != 35) || (equipped && c->Size < 14))
                { Unavailable("背包、兵装库或已装备栏未加载"); return; }
                for (int i = 0; i < c->Size; ++i)
                {
                    if (equipped && i != 0 && i != 13) continue;
                    var ptr = c->Items + i;
                    if (ptr->IsSymbolic || (ptr->ItemId == 0 && ptr->Quantity == 0)) continue;
                    if (ptr->ItemId == 0 || ptr->Quantity <= 0)
                    { Unavailable("装备槽位正在变化"); return; }
                    if (ptr->Quantity != 1 || ptr->IsCollectable()) continue;
                    uint id = ptr->GetBaseItemId();
                    if (id == 0) { Unavailable("背包物品编号待核对"); return; }
                    bool hq = ptr->IsHighQuality();
                    var slot = new WeaponSlot((int)type, i, id, hq ? id + 1_000_000u : id);
                    // Only an exact ClassJob.ItemSoulCrystal match can ever be selected.
                    if (!hq && (bag || type == BzInv.ArmorySoulCrystal || (equipped && i == 13)))
                        stones.TryAdd(id, slot);
                    if (type == BzInv.ArmorySoulCrystal || (equipped && i != 0)) continue;
                    if (!OmenTools.Interop.Game.Lumina.LuminaGetter.TryGetRow(id, out Lumina.Excel.Sheets.Item row) ||
                        (row.EquipSlotCategory.RowId != 0 && !row.EquipSlotCategory.IsValid))
                    { unknownMain = id; continue; }
                    if (row.EquipSlotCategory is not { IsValid: true, Value.MainHand: 1 })
                    { if (!bag) unknownMain = id; continue; }
                    if (row.ClassJobCategory.RowId == 0 || !row.ClassJobCategory.IsValid)
                    { unknownMain = id; continue; }
                    mains.Add((slot, row));
                }
            }

            // WeaponIdentity requires exactly one instance of the chosen ID and quality.
            var ambiguous = mains.GroupBy(x => x.Slot.Encoded).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            foreach (uint job in BozjaLoot.Jobs)
            {
                if (!OmenTools.Interop.Game.Lumina.LuminaGetter.TryGetRow(job, out Lumina.Excel.Sheets.ClassJob data) ||
                    data.ExpArrayIndex < 0 || data.ItemSoulCrystal.RowId == 0 || data.ClassJobParent.RowId == 0 ||
                    data.UnlockQuest.RowId == 0)
                { v.PendingWeapons.Add(job); v.WeaponIssues[job] = "职业、任务或灵魂水晶数据不完整"; continue; }
                ushort level = player->GetClassJobLevel((int)job, false);
                uint parent = data.ClassJobParent.RowId;
                uint crystal = data.ItemSoulCrystal.RowId;
                // ACN, SMN and SCH share experience. A level by itself cannot prove either job is open.
                bool hasStone = stones.TryGetValue(crystal, out var stone);
                if (level == 0)
                {
                    if (hasStone) v.PendingWeapons.Add(job);
                    v.WeaponIssues[job] = hasStone ? "已有对应灵魂水晶，职业等级待核实" : "尚未解锁";
                    continue;
                }
                if (!BzGame.QuestManager.IsQuestComplete(data.UnlockQuest.RowId))
                {
                    if (hasStone) v.PendingWeapons.Add(job);
                    v.WeaponIssues[job] = hasStone ?
                        $"{level} 级，解锁任务状态待核实（#{data.UnlockQuest.RowId}）" :
                        $"{level} 级，尚未完成特职解锁任务";
                    continue;
                }
                if (!hasStone)
                { v.WeaponIssues[job] = $"{level} 级，缺少对应灵魂水晶（#{crystal}）"; continue; }

                WeaponSlot best = default;
                (int Scope, uint ItemLevel, int Quality, int Equipped) score = default;
                int minLevel = int.MaxValue, refused = 0;
                uint refusedMain = 0;
                bool duplicates = false, occupied = false;
                foreach (var (slot, row) in mains)
                {
                    var category = row.ClassJobCategory.Value;
                    if (!WeaponClass(category, job)) continue;
                    if (ambiguous.Contains(slot.Encoded)) { duplicates = true; continue; }
                    if (slot.Container == (int)BzInv.EquippedItems && job != v.Job &&
                        (v.Job != parent || !WeaponEmptyCrystal()))
                    { occupied = true; continue; }
                    if (row.LevelEquip > level)
                    { minLevel = Math.Min(minLevel, (int)row.LevelEquip); continue; }
                    int error = BzGame.InventoryManager.CanEquip(slot.Id, player->Race, player->Sex, level,
                        (byte)job, player->GrandCompany, rank, null);
                    if (error != 0) { refused = error; refusedMain = slot.Id; continue; }
                    // Prefer job-only weapons over a higher-iLvl class weapon. Shared books are last.
                    int scope = parent != job && WeaponClass(category, parent) ? 1 : 2;
                    if ((job == 27 || job == 28) && category.SMN && category.SCH) scope = 0;
                    var next = (scope, row.LevelItem.RowId, slot.Id != slot.Encoded ? 1 : 0,
                                slot.Container == (int)BzInv.EquippedItems ? 1 : 0);
                    if (best.Id != 0 && next.CompareTo(score) <= 0) continue;
                    best = slot;
                    score = next;
                }
                if (best.Id == 0)
                {
                    if (unknownMain != 0) v.PendingWeapons.Add(job);
                    v.WeaponIssues[job] = refused != 0 ? $"{level} 级，主手 #{refusedMain} 不可装备（游戏提示 {refused}）" :
                        occupied ? $"{level} 级，共用主手已穿戴，当前水晶不能直接替换" :
                        duplicates ? $"{level} 级，存在多件同品质主手，无法唯一确认" :
                        unknownMain != 0 ? $"{level} 级，物品 #{unknownMain} 的主手适用职业待核实" :
                        minLevel != int.MaxValue ? $"{level} 级，已有主手最低要求 {minLevel} 级" :
                        $"{level} 级，背包、兵装库和身上均缺少可用主手";
                    continue;
                }
                v.Weapons[job] = new WeaponPlan(job, parent, best, stone);
            }
            if (!Same(v.Character) || Job != v.Job) { Unavailable("扫描时角色或职业已变化"); return; }
            foreach (var op in mgr->PendingOperations)
                if (!op.IsEmpty) { Unavailable("扫描时物品发生移动"); return; }
        }

        private static bool WeaponClass(Lumina.Excel.Sheets.ClassJobCategory c, uint id) => id switch
        {
            1 => c.GLA, 2 => c.PGL, 3 => c.MRD, 4 => c.LNC, 5 => c.ARC, 6 => c.CNJ, 7 => c.THM,
            19 => c.PLD, 20 => c.MNK, 21 => c.WAR, 22 => c.DRG, 23 => c.BRD, 24 => c.WHM,
            25 => c.BLM, 26 => c.ACN, 27 => c.SMN, 28 => c.SCH, 29 => c.ROG, 30 => c.NIN,
            31 => c.MCH, 32 => c.DRK, 33 => c.AST, 34 => c.SAM, 35 => c.RDM, 37 => c.GNB, 38 => c.DNC,
            _ => false
        };

        // These methods never select a gearset or change a saved set. The caller owns the
        // character, saved-set signature, phase, timeout, and final job+equipment readback.
        internal static unsafe bool CanEquipWeapon(WeaponPlan plan, out string why)
        {
            why = "主手、职业或灵魂水晶不匹配";
            if (Array.IndexOf(BozjaLoot.Jobs, plan.Job) < 0 || plan.BaseJob == 0 ||
                !OmenTools.Interop.Game.Lumina.LuminaGetter.TryGetRow(plan.Job, out Lumina.Excel.Sheets.ClassJob job) ||
                job.ClassJobParent.RowId != plan.BaseJob || job.ItemSoulCrystal.RowId != plan.Stone.Id ||
                !OmenTools.Interop.Game.Lumina.LuminaGetter.TryGetRow(plan.Main.Id, out Lumina.Excel.Sheets.Item main) ||
                main.EquipSlotCategory is not { IsValid: true, Value.MainHand: 1 } ||
                !main.ClassJobCategory.IsValid || !WeaponClass(main.ClassJobCategory.Value, plan.Job)) return false;

            if (!WeaponIdentity(plan.Main, 0, out bool equipped, out why) ||
                !WeaponIdentity(plan.Stone, 13, out bool crystal, out why)) return false;
            if (!equipped) return WeaponRoom(out why);
            if (crystal || WeaponEmptyCrystal()) return true;
            why = "当前水晶栏已占用";
            return false;
        }

        internal static unsafe bool WornPart(WeaponSlot expected, int destination) =>
            WeaponIdentity(expected, destination, out bool worn, out _) && worn;

        internal static unsafe bool EquipPart(WeaponSlot source, int destination)
        {
            if (!WeaponIdentity(source, destination, out bool worn, out _)) return false;
            if (worn) return true;
            ulong owner = DalamudServices.PlayerState.ContentId;
            if (!Ready(owner) || !ReadyToEquip()) return false;
            if (destination == 0)
            {
                if (!OmenTools.Interop.Game.Lumina.LuminaGetter.TryGetRow(source.Id, out Lumina.Excel.Sheets.Item item) ||
                    item.EquipSlotCategory is not { IsValid: true, Value.MainHand: 1 } ||
                    !WeaponRoom(out _)) return false;
            }
            else
            {
                // Only complete a verified base class. If the game equipped its own crystal,
                // leave that slot alone and let the caller re-read the resulting job.
                if (!WeaponEmptyCrystal()) return false;
                bool matches = false;
                foreach (uint id in BozjaLoot.Jobs)
                    if (OmenTools.Interop.Game.Lumina.LuminaGetter.TryGetRow(id, out Lumina.Excel.Sheets.ClassJob row) &&
                        row.ItemSoulCrystal.RowId == source.Id && row.ClassJobParent.RowId == Job)
                    { matches = true; break; }
                if (!matches) return false;
            }

            if (!Ready(owner) || !WeaponIdentity(source, destination, out worn, out _)) return false;
            if (worn) return true;
            var mgr = BzGame.InventoryManager.Instance();
            // Match RecommendedGearEnhancement. A zero result only means the request was accepted.
            return mgr != null && (destination == 0 || WeaponEmptyCrystal()) &&
                mgr->MoveItemSlot((BzInv)source.Container, (ushort)source.Slot,
                                  BzInv.EquippedItems, (ushort)destination, true) == 0;
        }

        private static unsafe bool WeaponIdentity(WeaponSlot part, int destination, out bool worn, out string why)
        {
            worn = false;
            why = "装备位置或品质无效";
            var shelf = destination == 0 ? BzInv.ArmoryMainHand : BzInv.ArmorySoulCrystal;
            var from = (BzInv)part.Container;
            if (destination is not (0 or 13) || part.Id is 0 or >= 1_000_000 ||
                (part.Encoded != part.Id && (destination != 0 || part.Encoded != part.Id + 1_000_000u)) ||
                part.Slot is < 0 or >= 100 ||
                (from != shelf && (from != BzInv.EquippedItems || part.Slot != destination) &&
                 from is not (BzInv.Inventory1 or BzInv.Inventory2 or BzInv.Inventory3 or BzInv.Inventory4)))
                return false;

            why = "装备或容器未就绪";
            if (!DalamudServices.Framework.IsInFrameworkUpdateThread ||
                !Same(DalamudServices.PlayerState.ContentId)) return false;
            var mgr = BzGame.InventoryManager.Instance();
            if (mgr == null) return false;
            foreach (var op in mgr->PendingOperations)
                if (!op.IsEmpty) { why = "物品正在移动"; return false; }

            bool atSource = false;
            int found = 0;
            for (int page = 0; page < 6; page++)
            {
                var type = page < 4 ? Containers[page] : page == 4 ? shelf : BzInv.EquippedItems;
                var c = mgr->GetInventoryContainer(type);
                if (c == null || c->Type != type || !c->IsLoaded || c->Items == null ||
                    c->Size is < 1 or > 100 || (page < 4 && c->Size != 35) ||
                    (page == 5 && c->Size != 14) || (type == from && part.Slot >= c->Size)) return false;
                for (int i = 0; i < c->Size; i++)
                {
                    var it = c->Items + i;
                    if (it->IsSymbolic || it->ItemId != part.Id || it->IsCollectable()) continue;
                    uint encoded = it->IsHighQuality() ? part.Id + 1_000_000u : part.Id;
                    if (encoded != part.Encoded) continue;
                    if (it->Quantity != 1 || it->Container != type || it->Slot != i || it->GetBaseItemId() != part.Id)
                        return false;
                    found++;
                    atSource |= type == from && i == part.Slot;
                    worn |= type == BzInv.EquippedItems && i == destination;
                }
            }
            if (found > 1) { why = $"存在多件同编号同品质装备 #{part.Encoded}，无法确认唯一一件"; return false; }
            if (found != 1 || (!worn && !atSource)) { why = $"装备 #{part.Encoded} 已移动或缺失"; return false; }
            why = "";
            return true;
        }

        private static unsafe bool WeaponEmptyCrystal()
        {
            var mgr = BzGame.InventoryManager.Instance();
            if (mgr == null) return false;
            var eq = mgr->GetInventoryContainer(BzInv.EquippedItems);
            if (eq == null || eq->Type != BzInv.EquippedItems || !eq->IsLoaded || eq->Items == null ||
                eq->Size != 14) return false;
            var it = eq->Items + 13;
            return !it->IsSymbolic && it->ItemId == 0 && it->Quantity == 0;
        }

        private static readonly BzInv[] WeaponShelves =
        [
            BzInv.ArmoryMainHand, BzInv.ArmoryOffHand, BzInv.ArmoryHead, BzInv.ArmoryBody,
            BzInv.ArmoryHands, default, BzInv.ArmoryLegs, BzInv.ArmoryFeets, BzInv.ArmoryEar,
            BzInv.ArmoryNeck, BzInv.ArmoryWrist, BzInv.ArmoryRings, BzInv.ArmoryRings, BzInv.ArmorySoulCrystal
        ];

        // Allow for every equipped piece becoming incompatible, including both rings.
        // Do not count an anticipated empty source slot, unconsumed box or unstored reward.
        private static unsafe bool WeaponRoom(out string why)
        {
            why = "背包、兵装库或已装备栏未就绪";
            var mgr = BzGame.InventoryManager.Instance();
            if (mgr == null) return false;
            var eq = mgr->GetInventoryContainer(BzInv.EquippedItems);
            if (eq == null || eq->Type != BzInv.EquippedItems || !eq->IsLoaded || eq->Items == null ||
                eq->Size != WeaponShelves.Length) return false;
            int bags = 0, overflow = 0;
            for (int page = 0; page < WeaponShelves.Length + 4; page++)
            {
                int slot = page - 4;
                if (slot == 5 || slot == 12) continue; // obsolete belt, second ring counted with the first
                int count = 0;
                if (slot >= 0)
                {
                    for (int i = slot; i <= (slot == 11 ? 12 : slot); i++)
                    {
                        var it = eq->Items + i;
                        if (it->IsSymbolic || (it->ItemId == 0 ? it->Quantity != 0 : it->Quantity != 1))
                            return false;
                        if (it->ItemId != 0) count++;
                    }
                    if (count == 0) continue;
                }
                var type = slot < 0 ? Containers[page] : WeaponShelves[slot];
                var c = mgr->GetInventoryContainer(type);
                if (c == null || c->Type != type || !c->IsLoaded || c->Items == null ||
                    c->Size is < 1 or > 100 || (slot < 0 && c->Size != 35)) return false;
                int free = 0;
                for (int i = 0; i < c->Size; i++)
                    if (!c->Items[i].IsSymbolic && c->Items[i].ItemId == 0 && c->Items[i].Quantity == 0) free++;
                if (slot < 0) bags += free;
                else if (slot == 13 && free < count) { why = "灵魂水晶栏没有空位"; return false; }
                else overflow += Math.Max(0, count - free);
            }
            if (bags < overflow)
            { why = $"换装预计至少需要背包空位 {overflow}，仅剩 {bags}"; return false; }
            why = "";
            return true;
        }

        // Preserve what was actually worn, including unsaved glamour and materia.
        // A gearset signature alone cannot describe the temporary outfit.
        private static unsafe string? EquipmentKey(BzGame.InventoryItem* it, BzInv container, int index,
            uint want=0, bool trackMove=false)
        {
            if (it->IsSymbolic) return null;
            if (it->ItemId==0) return it->Quantity==0 ? "" : null;
            if (it->Quantity!=1 || it->Container!=container || it->Slot!=index) return null;
            uint encoded=it->ItemId+((it->Flags & BzGame.InventoryItem.ItemFlags.HighQuality)!=0 ? 1_000_000u : 0u);
            if (want!=0 && encoded!=want) return null;
            var key=new System.Text.StringBuilder(96);
            key.Append(encoded).Append('/').Append((byte)it->Flags);
            // Repair and spiritbond can change without changing the loadout.
            // Keep both for the stricter, one-slot armory relocation witness.
            if(trackMove)key.Append('/').Append(it->Condition).Append('/').Append(it->SpiritbondOrCollectability);
            key.Append('/').Append(it->CrafterContentId)
                .Append('/').Append(it->GlamourId).Append('/').Append(it->Stains[0]).Append('/').Append(it->Stains[1]);
            for(int j=0;j<5;j++) key.Append('/').Append(it->Materia[j]).Append('/').Append(it->MateriaGrades[j]);
            return key.ToString();
        }
        internal static unsafe string[]? Outfit(ulong owner)
        {
            if (!Same(owner)) return null;
            var mgr=BzGame.InventoryManager.Instance();
            if (mgr==null) return null;
            foreach(var op in mgr->PendingOperations) if(!op.IsEmpty)return null;
            var eq=mgr->GetInventoryContainer(BzInv.EquippedItems);
            if (eq==null || !eq->IsLoaded || eq->Items==null || eq->Type!=BzInv.EquippedItems || eq->Size!=14)
                return null;
            var result=new string[14];
            for(int i=0;i<result.Length;i++)
            {
                var key=EquipmentKey(eq->Items+i,BzInv.EquippedItems,i);
                if(key==null)return null;
                result[i]=key;
            }
            return Same(owner) ? result : null;
        }

        // A main-hand change can automatically remove incompatible equipment.
        // Never accept a changed item or a missing compatible piece as our own.
        internal static unsafe bool Incompatible(string key,uint role)
        {
            int end=key.IndexOf('/');
            if (end<=0 || !uint.TryParse(key.AsSpan(0,end),out uint encoded) ||
                !OmenTools.Interop.Game.Lumina.LuminaGetter.TryGetRow(encoded%1_000_000u,out Lumina.Excel.Sheets.Item row) ||
                !row.ClassJobCategory.IsValid) return false;
            if (!WeaponClass(row.ClassJobCategory.Value,role)) return true;
            var player=BzGame.UI.PlayerState.Instance();
            if(player==null || !player->IsLoaded || role==0) return false;
            ushort level=player->GetClassJobLevel((int)role,false);
            return level!=0 && row.LevelEquip>level;
        }
        internal static unsafe ArmorRoom? ArmorSnapshot(ulong owner, int set, uint gear)
        {
            if (gear is < 30142 or > 30226 || set is < 0 or >= 100 || !Ready(owner)) return null;
            var sets=BzSets.Instance();
            var mgr=BzGame.InventoryManager.Instance();
            if (mgr==null || sets==null || !sets->IsValidGearset(set)) return null;
            var saved=sets->GetGearset(set);
            int part=(int)((gear-30142)%5), slot=part<3 ? part+2 : part+3;
            if(saved==null || saved->Items.Length!=14 || saved->Items[slot].ItemId==0) return null;
            uint expected=saved->Items[slot].ItemId;
            var type=Containers[4+part];
            var page=mgr->GetInventoryContainer(type);
            var eq=mgr->GetInventoryContainer(BzInv.EquippedItems);
            if (page==null || !page->IsLoaded || page->Items==null || page->Type!=type || page->Size!=35 ||
                eq==null || !eq->IsLoaded || eq->Items==null || eq->Type!=BzInv.EquippedItems || eq->Size!=14) return null;
            string? worn=EquipmentKey(eq->Items+slot,BzInv.EquippedItems,slot,expected,trackMove:true);
            if (worn==null) return null;
            var cells=new string[35];
            for(int i=0;i<cells.Length;i++)
            {
                string? key=EquipmentKey(page->Items+i,type,i,trackMove:true);
                if (key==null) return null;
                cells[i]=key;
            }
            return Ready(owner) ? new ArmorRoom(expected,worn,cells) : null;
        }

        internal static unsafe bool ReadyToEquip()
        {
            var manager=BzGame.ActionManager.Instance();
            return manager!=null && !manager->ActionQueued && manager->AnimationLock<=0 &&
                DalamudServices.ObjectTable.LocalPlayer is { IsCasting:false,IsDead:false } &&
                !LocalPlayerState.Instance().IsMoving;
        }

        internal static unsafe bool Equip(int index)
        {
            var sets = BzSets.Instance();
            return sets != null && sets->IsValidGearset(index) && sets->EquipGearset(index) == 0;
        }

        internal static unsafe bool CanUseItem(uint box)
        {
            var manager=BzGame.ActionManager.Instance();
            var ctx=BzContext.Instance();
            return box is >=30137 and <=30141 && manager!=null && ctx!=null && !ctx->IsAgentActive() &&
                ctx->BlockingAddonId==0 && !manager->ActionQueued && manager->AnimationLock<=0 &&
                !manager->IsRecastTimerActive(BzGame.ActionType.Item,box) && ReadyToEquip() &&
                manager->GetActionStatus(BzGame.ActionType.Item,box)==0;
        }
        internal static unsafe bool CofferSlot(uint box, int slot)
        {
            if (box is < 30137 or > 30141 || slot is < 0 or >= 140) return false;
            var mgr = BzGame.InventoryManager.Instance();
            if (mgr == null) return false;
            var item = mgr->GetInventorySlot(Containers[slot / 35],slot % 35);
            return item != null && !item->IsSymbolic && item->ItemId == box &&
                item->Quantity == 1 && item->Flags == 0;
        }
        internal static unsafe CofferPulse CofferState(uint box)
        {
            var a=BzGame.ActionManager.Instance();
            if(a==null || box is <30137 or >30141)return default;
            const BzGame.ActionType type=BzGame.ActionType.Item;
            return new(a->LastUsedActionSequence,a->LastHandledActionSequence,
                a->GetActionStatus(type,box),a->IsRecastTimerActive(type,box),
                a->ActionQueued,a->AnimationLock,ReadyToEquip());
        }
        internal static unsafe bool Open(uint box, int slot, out CofferReceipt? receipt)
        {
            receipt=null;
            if (!CofferSlot(box,slot) || !CanUseItem(box) ||
                DalamudServices.ObjectTable.LocalPlayer is not { } player ||
                !player.IsValid() || player.IsCasting || player.IsDead || player.CurrentHp==0) return false;
            var action=BzGame.ActionManager.Instance();
            var start=CofferState(box);
            if (action==null || !start.Idle || !CofferSlot(box,slot) || !CanUseItem(box))return false;
            // Same public item action as the BMR execution path. No normal-input
            // queue, second fallback, universal confirmation, or synthetic click.
            var location=player.Position;
            bool sent=action->UseActionLocation(BzGame.ActionType.Item,box,0xE0000000,&location,0xFFFFu);
            var after=CofferState(box);
            receipt=new(start,after,sent,Now);
            DebugOutput.Info($"[BozjaDuo {Revision}] 指定装备箱 {box} 格={slot} 请求={sent} 之前={start} 之后={after}");
            return true; // The independent inventory delta still decides success.
        }
    }
#endif

    internal readonly record struct CofferPulse(ushort Used,ushort Handled,uint Status,
        bool Recast,bool Queued,float Animation,bool Ready)
    {
        internal bool Idle=>Ready && Status==0 && !Recast && !Queued && Animation<=0 && float.IsFinite(Animation);
    }
    // Negative evidence is usable only after a synchronous rejection and
    // continuous, quiet, physically unchanged readbacks. Any uncertainty sticks.
    internal sealed class CofferReceipt(CofferPulse start,CofferPulse after,bool accepted,long sentAt)
    {
        private readonly long began=sentAt;
        private long last=sentAt;
        private bool blocked=accepted || !start.Idle || !after.Idle || start.Used!=start.Handled ||
            after.Used!=start.Used || after.Handled!=start.Handled;
        internal void Unknown()=>blocked=true;
        internal bool Unsent(CofferPulse state,long now,bool same)
        {
            if (blocked || !same || !state.Idle || state.Used!=start.Used || state.Handled!=start.Handled ||
                now<last || now-last>1000) { blocked=true;return false; }
            last=now;
            return now-began>=6000;
        }
    }

    internal sealed class InventoryUse
    {
        private enum ActionStep { Idle, Checking, Changing, Using, Returning, Restoring, Reviewing }
        private ActionStep phase;
        private readonly InventoryProbe verify = new();
        private InventoryView before = null!;
        private int targetSet, reserve, targetJobsMask;
        private CofferReceipt? receipt;
        private bool cofferRetried;
        private long minimumRevision, reconcileAfter;
        private bool awaitingBox;
        private (long Time,CofferPulse Pulse)? unspent;
        private string[]? originOutfit, temporaryOutfit;
        private uint job, box, item;
        private long limit;
        private bool observed, cancelled;
        private long earliestCheck;
        private int maxAttempts, attempts, waitMs;
        private long retryAt;
        private bool sourceChanged;
        private WeaponPlan? weapon;
        private bool crystalStep;
        private long mainReady;
        private uint temporaryJob;
        // before is the immutable battle loadout. The previous temporary weapon is
        // a retry/rollback witness for a single transition, never a new origin.
        private WeaponPlan? previous;
        private int previousSet;
        private uint SourceJob => previous?.Job ?? before.Job;
        private int SourceSet => previous.HasValue ? previousSet : before.Set;
        private bool NeedChange => previous.HasValue || Restored && job!=before.Job;
        private static bool Worn(WeaponPlan w) =>
            InventoryPort.WornPart(w.Main,0) && (w.Stone.Id==0 || InventoryPort.WornPart(w.Stone,13));
        private bool MainWorn => weapon is { } w && InventoryPort.WornPart(w.Main,0);
        private bool SameOutfit(string[]? expected) => expected is {Length:14} &&
            InventoryPort.Outfit(before.Character) is { } live && expected.SequenceEqual(live);
        private bool OriginalWorn() => SameOutfit(originOutfit) &&
            (!before.GearSignatures.ContainsKey(before.Set) || Matches(before.Set,before.Job,true));
        private bool TargetWorn => weapon is { } w ? Worn(w) && SameOutfit(temporaryOutfit) : Matches(targetSet,job,true);
        private bool SourceIntact(uint current,int set) =>
            current==SourceJob && set==SourceSet &&
            (previous is { } source ? Worn(source) && SameOutfit(temporaryOutfit) && Matches(before.Set,before.Job,false) :
                SameOutfit(originOutfit) && Matches(before.Set,before.Job,true));
        private bool CanReturn(uint current,int set) => weapon is { } w ?
            current==temporaryJob && set==targetSet && SameOutfit(temporaryOutfit) &&
                (temporaryJob==w.Job ? Worn(w) : MainWorn) :
            current==job && set==targetSet && Matches(targetSet,job,true);

        private bool CaptureTransition(WeaponPlan plan,uint current,int set)
        {
            if(set!=targetSet || !Matches(before.Set,before.Job,false))return false;
            var prior=temporaryOutfit ?? originOutfit;
            if(prior is not {Length:14} || InventoryPort.Outfit(before.Character) is not {Length:14} live)
                return false;
            // Once a temporary job has been observed it cannot acquire or remove
            // any other piece. The crystal may fill only the vacant base-class slot.
            bool first=mainReady==0;
            if(!first && (prior[0]!=live[0] ||
                prior[13]!=live[13] && !(prior[13].Length==0 && current==plan.Job && Worn(plan))))return false;
            if(current!=plan.Job && live[13].Length!=0)return false;
            for(int i=1;i<13;++i)
                if(prior[i]!=live[i] && !(first && live[i].Length==0 && prior[i].Length!=0 &&
                    (InventoryPort.Incompatible(prior[i],current) ||
                     plan.BaseJob!=current && InventoryPort.Incompatible(prior[i],plan.BaseJob))))return false;
            temporaryOutfit=live;
            return true;
        }
        private string Progress => $"第 {attempts}/{maxAttempts} 次，剩余 {Math.Max(0,limit-InventoryPort.Now+999)/1000} 秒";
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        // Separate the previous change from the last confirmed coffer. Neither
        // animation unlock nor a successful request proves the server is ready.
        private long equipAfter;
        private bool slowEquip;
        private long changeFromBox;
        // Arrival can precede server-side equip eligibility. Keep the six-second
        // job change floor, wait for usable controls below, and back off after any retry.
        private long ReadyAfterBox(long now) => now + (maxAttempts<2 || slowEquip ? 5500 : 4800);
        private long NextEquip(long now) => now+(maxAttempts<2 || slowEquip ? 12_000 : 6_000);
#endif
        internal bool Running => phase != ActionStep.Idle;
        internal bool Opened { get; private set; }
        internal bool Restored { get; private set; } = true;
        internal bool Pending { get; private set; }
        internal string Error { get; private set; } = "";
        internal string RecoveryNote => before == null || (!Pending && Restored) ? "" :
            $"原职业 {before.Job}、原套装 {before.Set+1}、目标职业 {job}、装备箱 {box}、目标物品 {item}，" +
            $"已核实开箱={Opened}，已收 {ConfirmedCount} 件，原套装已归还={Restored}，操作待核对={Pending}。{Error}";
        internal string Status => phase switch
        {
            ActionStep.Checking => $"复查装备箱 {box} 与缺件 · 已收 {ConfirmedCount} 件",
            ActionStep.Reviewing => $"已核实 {ConfirmedCount} 件，检查下一箱和可用主手",
            ActionStep.Changing => $"等待目标职业和套装生效 · {Progress}",
            ActionStep.Using => "核对装备箱扣除和新装备到账",
            ActionStep.Returning => "已核对开箱结果，等待可换装时恢复原职业",
            ActionStep.Restoring => $"等待原职业和套装恢复 · {Progress}",
            _ => Error.Length > 0 ? Error : Opened ? "装备已到账，职业已归还" : ""
        };

        // Caller owns the remaining authorizations. A later addition cannot widen this batch.
        private HashSet<uint>? authority;
        private Func<bool>? permitted;
        private readonly HashSet<uint> frozen = new();
        private readonly Dictionary<uint,uint> credited = new();
        private readonly Dictionary<uint,ArmorRoom> rooms = new();
        internal int ConfirmedCount => credited.Count;

        internal void AllowFollowing(HashSet<uint> remaining, Func<bool> mayContinue)
        {
            if (phase!=ActionStep.Checking || !Restored || permitted!=null || cancelled || ConfirmedCount!=0) return;
            permitted=mayContinue;
            if (!before.WeaponScan) return; // legacy set-only callers keep the one-box contract
            authority=remaining;
            foreach(uint id in BozjaLoot.Boxes)
                if (id!=box && remaining.Contains(id) && before.BagCount(id)==1 && before.Slots.ContainsKey(id))
                    frozen.Add(id);
        }

        private bool Authorized()
        {
            try { return !cancelled && (permitted==null || permitted()); }
            catch { return false; }
        }
        private bool ReceiptsIntact(InventoryView v)
        {
            foreach(var pair in credited)
                if (v.Bag.GetValueOrDefault(pair.Key)!=0 || v.Live.GetValueOrDefault(pair.Value)!=1) return false;
            return true;
        }
        private bool SameSlot(InventoryView v,uint id) =>
            before.Slots.TryGetValue(id,out var a) && v.Slots.TryGetValue(id,out var b) && a==b;
        private bool StillHeld(InventoryView v,uint id) => authority?.Contains(id)==true &&
            frozen.Contains(id) && !credited.ContainsKey(id) && v.Bag.GetValueOrDefault(id)==1 && SameSlot(v,id);
        private bool HasPlan(InventoryView v,uint role)
        {
            if (v.Job==role) return true;
            if (!before.WeaponScan) return v.CanSwitch(role);
            // The temporary job normally has no saved set. Its authority comes from
            // the separately verified original signature and its own worn weapon.
            return before.CanSwitch(role) && v.WeaponScan && v.Weapons.ContainsKey(role) &&
                !v.PendingWeapons.Contains(role) && (Restored ? v.CanSwitch(role) : role!=before.Job);
        }
        private int? Count(InventoryView v,uint id) => observed ? v.Observed(id) : v.Total(id);

        // A temporary job may park the original piece in the last free armory slot.
        // Preserve a separate pre-switch witness per slot, never borrow another slot's.
        private void CaptureRoom(InventoryView v,uint id)
        {
            uint gear=BozjaLoot.Gear(id,job);
            if (before.FreeArmory(gear)!=1 || v.FreeArmory(gear)!=1 || !SameSlot(v,id)) return;
            var sample=InventoryPort.ArmorSnapshot(before.Character,before.Set,gear);
            if (sample!=null && sample.Worn.Length!=0) rooms[id]=sample;
        }
        private int Space(InventoryView v,uint gear)
        {
            int free=v.FreeArmory(gear);
            if (free!=0 || Restored || Pending || !weapon.HasValue || v.Job==before.Job) return free;
            uint id=30137+(gear-30142)%5;
            return rooms.TryGetValue(id,out var sample) && SameSlot(v,id) &&
                sample.Parked(InventoryPort.ArmorSnapshot(before.Character,before.Set,gear)) ? 1 : 0;
        }
        private bool Valid(InventoryView v) => item != 0 && v.Character == before.Character &&
            BozjaLoot.TargetsJob(targetJobsMask,job) && before.TargetJobsMask==targetJobsMask &&
            v.Host.Length > 0 && v.Host == before.Host && v.Revision>=minimumRevision &&
            HasPlan(v,job) && reserve is >= 0 and < 140 &&
            v.BagFree > reserve && Space(v,item)>0 && v.BagCount(box) == 1 && SameSlot(v,box) &&
            Count(v,item)==0 && (ConfirmedCount==0 || StillHeld(v,box) && ReceiptsIntact(v));

        internal void Begin(InventoryView snapshot, uint box, uint targetJob, int reserve, bool observedOnly, int retries=3, int timeoutSeconds=30)
        {
            if (Running || Pending || !Restored) return;
            authority=null;
            permitted=null;
            previous=null;
            weapon=null;
            frozen.Clear();
            credited.Clear();
            rooms.Clear();
            before = snapshot;
            minimumRevision=snapshot.Revision;
            reconcileAfter=0;
            awaitingBox=false;
            unspent=null;
            originOutfit=temporaryOutfit=null;
            targetJobsMask = snapshot.TargetJobsMask;
            restoredScan=false;
            maxAttempts=1+Math.Clamp(retries,0,20);
            waitMs=1000*Math.Clamp(timeoutSeconds,4,120);
            signatureConflict=null;
            this.box = box;
            this.reserve = reserve;
            observed = observedOnly;
            job = targetJob;
            item = BozjaLoot.Gear(box, job);
            cancelled = Opened = false;
            cofferRetried=false;receipt=null;
            Error = "";
            if (job != snapshot.Job && snapshot.WeaponScan && !snapshot.GearSignatures.ContainsKey(snapshot.Set))
            { Error = "原战斗装备暂时无法恢复，已保留装备箱 · " + snapshot.OriginIssue; return; }
            if (snapshot.Revision<0 || !Valid(snapshot)) { Error = "目标装备、库存或职业不符合开箱条件"; return; }
            originOutfit=InventoryPort.Outfit(before.Character);
            if(originOutfit==null){Error="当前穿戴未就绪，保留装备箱";return;}
            mainReady=0;crystalStep=false;temporaryJob=job;
            if(job!=snapshot.Job && snapshot.WeaponScan)
            {
                if(!snapshot.Weapons.TryGetValue(job,out var w))
                {Error=snapshot.WeaponIssues.GetValueOrDefault(job,"未能核对对应主手");return;}
                if(!InventoryPort.CanEquipWeapon(w,out var issue)){Error=issue;return;}
                weapon=w;
            }
            targetSet = job == before.Job || weapon.HasValue ? before.Set : before.Sets[job];
            Check();
        }
        private void Confirm(InventoryView receipt)
        {
            awaitingBox=false;
            Pending=false;
            if (!credited.TryAdd(box,item)) { Return("装备箱已有到账记录，停止重复处理");return; }
            Opened=true;
            phase=ActionStep.Reviewing;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            changeFromBox=ReadyAfterBox(InventoryPort.Now);
            equipAfter=Math.Max(equipAfter,changeFromBox);
            DebugOutput.Info($"[BozjaDuo {Revision}] 已确认箱={box} 职业={job} 装备={item} 累计={ConfirmedCount}");
#endif
            if (!ReceiptsIntact(receipt)) { Return("前次开箱的到账记录已变化，已停止");return; }
            if (!Authorized()) { Return("已停止开箱，已核实本次到账");return; }
            if (frozen.Count==0) { Return("");return; }
            CheckReceipts(verify,job,targetSet);
            limit=InventoryPort.Now+60_000;
        }

        private bool restoredScan;
        private void CheckReceipts(InventoryProbe probe,uint expectedJob,int expectedSet)
        {
            // Always start with the original, pre-open view. Do not chain partial
            // results or transfer authority from one batch to the next.
            var start=before;
            bool home=Restored;
            int count=ConfirmedCount;
            bool Unchanged()=>ReferenceEquals(start,before) && count==ConfirmedCount && !Pending &&
                home==Restored && Authorized() && InventoryPort.Job==expectedJob && InventoryPort.Set==expectedSet &&
                (home ? OriginalWorn() :
                    TargetWorn && Matches(start.Set,start.Job,false));
            probe.BeginAfterOpen(start,observed,expectedJob,expectedSet,credited,Unchanged,minimumRevision);
        }
        internal bool VerifyRestored(InventoryProbe probe,ulong owner,InventoryView source,bool scope)
        {
            if(restoredScan || probe.Running || Running || Pending || !Restored || !Opened ||
                Error.Length!=0 || ConfirmedCount==0 || !ReferenceEquals(source,before) ||
                source.Character!=owner || observed!=scope || !Authorized())return false;
            restoredScan=true;
            CheckReceipts(probe,source.Job,source.Set);
            return probe.Running;
        }

        private void Review(uint current,int set)
        {
            if (current!=job || set!=targetSet || !Restored && (!TargetWorn || !Matches(before.Set,before.Job,false)))
            { Return("连续开箱时职业、穿戴或原套装变化，停止后续操作");return; }
            verify.Tick();
            if (verify.Running) return;
            if (verify.Result is not { } v || v.Character!=before.Character || v.Host!=before.Host || v.Revision<minimumRevision ||
                v.Job!=job || v.Set!=targetSet || !ReceiptsIntact(v) || !Authorized())
            { Return(verify.Error.Length>0 ? verify.Error : "后续箱的宿主、穿戴、权限或前次到账记录变化");return; }
            minimumRevision=v.Revision;
            foreach(uint id in frozen)
                if (!StillHeld(v,id)) { Return("后续箱的授权、数量或格位变化，已保留");return; }

            // Ordinary planning, restricted to the unspent part of this batch. Prefer
            // the current temporary job. An unavailable or changed original is never
            // reacquired mid-batch to manufacture an intermediate source signature.
            // At most one armor snapshot per part, even if 17 jobs lack this piece.
            var free=(int[])v.Free.Clone();
            foreach(uint id in frozen)
                free[id-30137]=Space(v,BozjaLoot.Gear(id,job));
            var plan=BozjaLoot.Plan(before.Character,v.Job,id=>Count(v,id),v.BagCount,
                role=>HasPlan(v,role),v.BagFree,reserve,gear=>free[(gear-30142)%5],frozen.Contains,
                targetJobsMask:targetJobsMask);
            if (plan.Action is not (BozjaLoot.Step.Switch or BozjaLoot.Step.Open))
            {
                bool missing=false;
                foreach(uint id in frozen)
                    foreach(uint role in BozjaLoot.Jobs)
                        if (BozjaLoot.TargetsJob(targetJobsMask,role) &&
                        Count(v,BozjaLoot.Gear(id,role)) is not >0) missing=true;
                Return(!missing ? "" : plan.Action switch
                {
                    BozjaLoot.Step.Full => "后续开箱的背包空位不足，已保留",
                    BozjaLoot.Step.ArmoryFull => "后续开箱的兵装库空位不足，已保留",
                    BozjaLoot.Step.Unknown => "后续装备或库存未核实，已保留",
                    _ => "剩余箱仍有缺件，未核实可用主手或水晶，已保留"
                });
                return;
            }
            if (!StillHeld(v,plan.Box) || Count(before,plan.Item)!=0 || Count(v,plan.Item)!=0)
            { Return("后续箱的原始缺件或授权已变化，已保留");return; }

            if (plan.Job!=job)
            {
                if ((!Restored && !weapon.HasValue) || !v.Weapons.TryGetValue(plan.Job,out var next) ||
                    next.Job!=plan.Job || !InventoryPort.CanEquipWeapon(next,out _))
                { Return("后续开箱主手或水晶不可用，已保留");return; }
                previous=weapon;
                previousSet=targetSet;
                weapon=next;
                job=plan.Job;
                temporaryJob=job;
                targetSet=v.Set;
                mainReady=0;
                crystalStep=false;
            }
            box=plan.Box;
            item=plan.Item;
            cofferRetried=false;receipt=null;
            Check(); // exact per-item snapshot again before changing, then again before dispatch
        }

        private void Check(bool changedWeapon=false)
        {
            phase = ActionStep.Checking;
            earliestCheck=InventoryPort.Now+350;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            // The local job changes before the game settles a new main hand.
            // Delay only the first item after a job change, never each box in a batch.
            if(changedWeapon && !Restored && !NeedChange && temporaryJob==job)
                earliestCheck=InventoryPort.Now+1550;
#endif
            verify.Check(before.Character, box, item);
            limit = InventoryPort.Now + 35_000;
        }
        private (string Saved,string Current)? signatureConflict;
        private bool Matches(int set, uint role, bool equipped)
        {
            signatureConflict=null;
            if (!before.GearSignatures.TryGetValue(set, out var original)) return false;
            string current=InventoryPort.Signature(set,role,equipped);
            if (current==original) return true;
            signatureConflict=(original,current);
            return false;
        }
        private string SignatureConflict()
        {
            if (signatureConflict is not { } diff) return $"，{phase} 当前职业 {InventoryPort.Job} 套装 {InventoryPort.Set}";
            if (diff.Current.Length==0) return "，穿戴校验未通过，请用 diag 核对";
            // Saved signature is visibility, two facewear IDs, then one field per gear slot.
            var prior=diff.Saved.Split(';');
            var now=diff.Current.Split(';');
            for (int i=0; i<Math.Min(prior.Length,now.Length); ++i)
            {
                if (prior[i]==now[i]) continue;
                string name=i==0?"显示设置":i<3?$"面饰{i}":$"槽{i-3}";
                return $"，切换前后套装记录变化 {name} {prior[i]}/{now[i]}";
            }
            return "，切换前后套装记录长度变化";
        }

        private void SendEquip(bool returning, bool first)
        {
            long now=InventoryPort.Now;
            if(first)
            {
                attempts=0;
                limit=now+waitMs;
                sourceChanged=false;
                phase=returning ? ActionStep.Restoring : ActionStep.Changing;
            }
            if(attempts>=maxAttempts || now>=limit || !returning && cancelled)return;
            int index=returning ? before.Set : targetSet;
            ++attempts;
            retryAt=now+4000;
            Restored=false;
            Pending=true;
            bool requested=!returning && weapon is { } plan ?
                InventoryPort.EquipPart(crystalStep?plan.Stone:plan.Main,crystalStep?13:0) : InventoryPort.Equip(index);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if((!crystalStep || returning) && attempts>1)slowEquip=true;
            string action=returning ? $"恢复原职业 套装={index+1}" :
                weapon is { } change ? $"切换开箱职业 {job} {(crystalStep?"水晶":"主手")}={(crystalStep?change.Stone.Id:change.Main.Id)}" :
                $"切换开箱职业 套装={index+1}";
            DebugOutput.Info($"[BozjaDuo {Revision}] {action} {Progress} 请求={requested}");
#endif
        }

        private void RetryEquip(bool returning, uint current, int set)
        {
            // Never equip over a player's unrelated choice. Neither retry path can reissue a coffer use.
            int dest=returning ? before.Set : targetSet;
            uint destJob=returning ? before.Job : job;
            if(sourceChanged || InventoryPort.Now<retryAt || !returning && cancelled)return;
            bool intact=returning ?
                CanReturn(current,set) && Matches(before.Set,before.Job,false) :
                SourceIntact(current,set);
            if(!intact){sourceChanged=true;return;}
            if (!returning && !(weapon is { } w ? InventoryPort.CanEquipWeapon(w,out _) : Matches(dest,destJob,false)))
            {
                // A missing destination must block further requests, but does not
                // invalidate a verified previous source once the timeout expires.
                retryAt=limit;
                return;
            }
            if (attempts>=maxAttempts)
            {
                if (!returning && previous.HasValue)
                {
                    // A late success may follow a rejected-looking request. Do not
                    // dispatch anything until the change window has closed.
                    return;
                }
                Halt($"换职已尝试 {attempts} 次，原套装 {before.Set+1}，当前套装 {set+1}，请核对装备");
                return;
            }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(!InventoryPort.ReadyToEquip())return;
#endif
            SendEquip(returning,false);
        }

        private void CheckWeapon(WeaponPlan w,uint current,int set)
        {
            if(!MainWorn)
            {
                if(mainReady!=0 || current!=SourceJob || set!=SourceSet)sourceChanged=true;
                RetryEquip(false,current,set);return;
            }
            long now=InventoryPort.Now;
            // The original class may already wear the selected weapon with an empty stone slot.
            if(current==SourceJob && current!=w.BaseJob)return;
            if(current!=w.Job && current!=w.BaseJob){sourceChanged=true;return;}
            if(sourceChanged || !CaptureTransition(w,current,set))
            { Halt("换职期间穿戴或套装变化，未覆盖玩家选择，请恢复原装备后复查");return; }
            if(mainReady==0)mainReady=now+850;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if (temporaryJob!=current) equipAfter=NextEquip(now); // failed crystal or cancel on the base class
#endif
            previous=null; // the new main and class have both been observed
            targetSet=set;temporaryJob=current;
            if(current==job && TargetWorn)
            {
                Pending=false;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                equipAfter=NextEquip(now);
#endif
                if(cancelled)Return("已取消开箱");else Check(changedWeapon:true);
                return;
            }
            if(now<mainReady)return;
            if(cancelled)
            {
                if(crystalStep)return; // a submitted crystal may still arrive
                Pending=false;Return("已取消开箱");return;
            }
            if(current!=w.BaseJob || current==w.Job || w.Stone.Id==0 || sourceChanged)return;
            if(crystalStep && now<retryAt)return;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(!InventoryPort.ReadyToEquip())return;
#endif
            if(!Matches(before.Set,before.Job,false)){Halt("原战斗装备已变化，未处理水晶");return;}
            if(!crystalStep){attempts=0;crystalStep=true;}
            if(attempts>=maxAttempts)return;
            SendEquip(false,false);
        }

        internal void Cancel()
        {
            cancelled = true;
            if (phase is ActionStep.Checking or ActionStep.Reviewing) Return("已取消开箱");
        }
        private void Return(string error)
        {
            verify.Cancel();
            // A cancelled or failed preflight still wears the prior temporary
            // weapon. It is the only safe source for restoring the battle set.
            if (previous is { } prior)
            {
                weapon=prior;
                temporaryJob=prior.Job;
                targetSet=previousSet;
                previous=null;
            }
            Error = error;
            phase = Restored ? ActionStep.Idle : ActionStep.Returning;
            limit = InventoryPort.Now + 28_000;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            // Inventory can be updated before the item-use animation has finished.
            earliestCheck=Opened ? Math.Max(InventoryPort.Now,changeFromBox) : InventoryPort.Now+450;
#endif
        }
        private void Halt(string error)
        {
            verify.Cancel();
            reconcileAfter=phase is ActionStep.Changing or ActionStep.Restoring or ActionStep.Using ?
                Math.Max(InventoryPort.Now,limit) : InventoryPort.Now;
            Error = error;
            phase = ActionStep.Idle;
        }

        // Only the explicit, stopped-session inventory review may settle an
        // interrupted operation. It cannot equip, consume or continue the batch.
        internal bool TryReconcile(InventoryView snapshot,out string reason)
        {
            var prior=unspent;
            unspent=null;
            reason="操作仍在进行或无需复查";
            if(Running || before==null || !Pending && Restored)return false;
            try
            {
                reason="请等候上一笔操作结算，再检查原角色的库存";
                if(snapshot.ReadStarted<reconcileAfter || !InventoryPort.Ready(before.Character))return false;
                reason="请重新核对原角色及同一 Omni 实例的最新库存";
                if(ReferenceEquals(snapshot,before) || snapshot.Character!=before.Character ||
                    snapshot.Host!=before.Host || snapshot.Revision<minimumRevision ||
                    snapshot.Revision<verify.HighestFor(before.Character,before.Host) || !snapshot.FullReview)
                    return false;
                minimumRevision=snapshot.Revision;
                reason=$"请先恢复原职业 {before.Job}、套装 {before.Set+1} 和全部原穿戴，再复查";
                if(snapshot.Job!=before.Job || snapshot.Set!=before.Set ||
                    InventoryPort.Job!=before.Job || InventoryPort.Set!=before.Set || !OriginalWorn() ||
                    before.GearSignatures.TryGetValue(before.Set,out var saved) &&
                        snapshot.GearSignatures.GetValueOrDefault(before.Set)!=saved)return false;

                var now=new InventoryView(before.Character);
                InventoryPort.Read(now,countsOnly:true);
                reason="原角色的装备箱或到账装备尚未核实，请稍后复查";
                if(now.Job!=before.Job || now.Set!=before.Set || !ReceiptsIntact(snapshot) ||
                    !ReceiptsIntact(now) || credited.Any(p=>snapshot.BagCount(p.Key)!=0 ||
                        snapshot.Observed(p.Value) is not >0))return false;
                bool arrived=awaitingBox && snapshot.BagCount(box)==0 && snapshot.Observed(item)>0 &&
                    snapshot.Live.GetValueOrDefault(item)==1 && now.Bag.GetValueOrDefault(box)==0 &&
                    now.Live.GetValueOrDefault(item)==1;
                if(!credited.ContainsKey(box) && !arrived)
                {
                    // Debit without credit (or the inverse) cannot be reconciled.
                    if(snapshot.BagCount(box)==1 && !SameSlot(snapshot,box) &&
                        before.Slots.TryGetValue(box,out int originalSlot))
                        reason=$"装备箱 {box} 已移动，请放回背包第 {originalSlot/35+1} 页第 {originalSlot%35+1} 格再复查";
                    if(snapshot.BagCount(box)!=1 || !SameSlot(snapshot,box) || Count(snapshot,item)!=0 ||
                        now.Bag.GetValueOrDefault(box)!=1 || now.Live.GetValueOrDefault(item)!=0 ||
                        !InventoryPort.CofferSlot(box,before.Slots[box]))return false;
                    if(awaitingBox)
                    {
                        // A quiet bag at a single instant cannot disprove delayed delivery.
                        var pulse=InventoryPort.CofferState(box);
                        if(!pulse.Idle || pulse.Used!=pulse.Handled)return false;
                        reason="装备箱仍在原格，暂未见到账。请间隔 6 秒再复查一次";
                        if(prior is not { } first || first.Pulse!=pulse)
                        { unspent=(InventoryPort.Now,pulse);return false; }
                        if(snapshot.ReadStarted-first.Time<6000)
                        { unspent=first;return false; }
                    }
                }
                if(!InventoryPort.Ready(before.Character) || InventoryPort.Job!=before.Job ||
                    InventoryPort.Set!=before.Set || !OriginalWorn())return false;
                if(arrived && !credited.TryAdd(box,item))return false;
                Opened=ConfirmedCount!=0;
                awaitingBox=Pending=false;
                Restored=true;
                cancelled=true;
                authority=null;
                permitted=null;
                frozen.Clear();
                receipt=null;
                Error="";
                reason=arrived ? "已核实迟到的装备和原穿戴，可重新启动" : "已核实装备箱、到账记录和原穿戴，可重新启动";
                return true;
            }
            catch(Exception ex)
            {
                reason=$"复查暂不可用（{ex.GetType().Name}），仍保留待核记录";
                return false;
            }
        }

        internal void Tick()
        {
            if (!Running) return;
            try
            {
                if (!InventoryPort.Same(before.Character)) { Halt("角色或场景已变化，请核对装备"); return; }
                if (!cancelled && phase is not (ActionStep.Returning or ActionStep.Restoring) && !Authorized())
                {
                    Cancel();
                    if (!Running) return;
                }
                if (InventoryPort.Now >= limit)
                {
                    if (phase is ActionStep.Checking or ActionStep.Reviewing) Return("库存复查超时");
                    else Halt(phase == ActionStep.Using ? "开箱结果未明，请核对箱子、装备和职业" :
                        "职业切换未确认，请核对原套装"+SignatureConflict());
                    return;
                }
                if (!InventoryPort.Ready(before.Character))
                { if(phase==ActionStep.Using)receipt?.Unknown();return; }
                uint current = InventoryPort.Job;
                int set = InventoryPort.Set;
                switch (phase)
                {
                    case ActionStep.Reviewing:
                        Review(current,set);
                        return;
                    case ActionStep.Checking:
                        if(InventoryPort.Now<earliestCheck)return;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                        if(NeedChange && (InventoryPort.Now<equipAfter || !InventoryPort.ReadyToEquip()))return;
                        if(!InventoryPort.CanUseItem(box))return;
#endif
                        verify.Tick();
                        if (verify.Running) return;
                        if (!Authorized() || verify.Result is not { } v || !Valid(v))
                        {
                            Return(verify.Error.Length > 0 ? verify.Error :
                                verify.Result is { } changed && changed.Host==before.Host && changed.Revision<minimumRevision ?
                                "Omni 库存版本回退，保留装备箱" : "库存或职业已变化，未开箱");
                            return;
                        }
                        minimumRevision=v.Revision;
                        if (NeedChange)
                        {
                            if (v.Job!=current || v.Set!=set || !SourceIntact(current,set) ||
                                (weapon is { } chosen ? !v.Weapons.TryGetValue(job,out var fresh) || fresh!=chosen ||
                                 !InventoryPort.CanEquipWeapon(chosen,out _) : !Matches(targetSet, job, false)))
                            { Return("战斗装备、主手或水晶变化，未换装"); return; }
                            if (weapon.HasValue)
                            {
                                CaptureRoom(v,box);
                                foreach(uint id in frozen) if (id!=box) CaptureRoom(v,id);
                            }
                            SendEquip(false,true);
                            return;
                        }
                        if (current != job || set != targetSet || v.Job != job || v.Set != targetSet ||
                            InventoryPort.Job != job || InventoryPort.Set != targetSet ||
                            (Restored ? !OriginalWorn() : !TargetWorn))
                        {
                            Return("目标职业或套装变化，未开箱");
                            return;
                        }
                        if (!Restored && !Matches(before.Set, before.Job, false))
                        {
                            Halt("原套装已变化，保留装备箱，请核对当前职业");
                            return;
                        }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                        if(!InventoryPort.CanUseItem(box))
                        {
                            earliestCheck=InventoryPort.Now+500;
                            verify.Check(before.Character,box,item);
                            return;
                        }
#endif
                        // Consume each follow-up authorization at its sole dispatch.
                        if (ConfirmedCount!=0 &&
                            (authority==null || !frozen.Remove(box) || !authority.Remove(box)))
                        { Return("追加开箱授权变化，已保留");return; }
                        Pending = true;
                        awaitingBox=true;
                        phase = ActionStep.Using;
                        limit = InventoryPort.Now + 15_000;
                        if (!InventoryPort.Open(box, v.Slots[box], out receipt))
                        {
                            awaitingBox=false;
                            Pending = false;
                            Return("装备箱已移动或暂不可用，未开箱");
                        }
                        return;
                    case ActionStep.Changing:
                        if(weapon is { } wpn){CheckWeapon(wpn,current,set);return;}
                        if (current != job || set != targetSet)
                        { RetryEquip(false,current,set);return; }
                        sourceChanged=true;
                        if(!Matches(targetSet, job, true))return;
                        Pending = false;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                        equipAfter=NextEquip(InventoryPort.Now);
#endif
                        if (cancelled) Return("已取消开箱");
                        else Check(changedWeapon:true);
                        return;
                    case ActionStep.Using:
                        if (current != job || set != targetSet || (Restored ? !OriginalWorn() :
                            !TargetWorn || !Matches(before.Set,before.Job,false)))
                        { Halt("开箱后职业或穿戴已变化，请恢复原装备后复查"); return; }
                        var now = new InventoryView(before.Character);
                        // A bag operation can still be pending after an accepted use. Poll only
                        // until the existing deadline and never reissue or equip underneath it.
                        try { InventoryPort.Read(now, countsOnly: true); }
                        catch (InvalidOperationException) when (InventoryPort.Same(before.Character)) { receipt?.Unknown(); return; }
                        if (now.Job != job || now.Set != targetSet) { Halt("核对到账时职业或套装已变化"); return; }
                        int held=now.Bag.GetValueOrDefault(box);
                        int received=now.Live.GetValueOrDefault(item);
                        if (held==0 && received==1) { Confirm(now);return; }
                        if(receipt!=null && receipt.Unsent(InventoryPort.CofferState(box),InventoryPort.Now,
                            held==1 && received==0 && ReceiptsIntact(now) &&
                            before.Slots.TryGetValue(box,out int at) && InventoryPort.CofferSlot(box,at)))
                        {
                            if((!Restored && (!CanReturn(current,set) || !Matches(before.Set,before.Job,false))) ||
                                (Restored && (current!=before.Job || set!=before.Set)))
                            { Halt("原套装或当前装备变化，停止核对");return; }
                            receipt=null;
                            awaitingBox=false;
                            Pending=false;
                            // Never reinsert consumed follow-up authorizations. Only the
                            // initial coffer may get one new, fully verified attempt.
                            if(!cofferRetried && ConfirmedCount==0 && maxAttempts>1 && Authorized())
                            {
                                cofferRetried=true;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                                DebugOutput.Info($"[BozjaDuo {Revision}] 箱 {box} 同步拒绝，6秒连续空闲、序号与实物未变，重新核实后至多再试一次");
#endif
                                Check();
                            }
                            else Return("使用装备箱被拒绝，原格与实物未变，保留箱子并恢复原职业");
                        }
                        return;
                    case ActionStep.Returning:
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                        if(InventoryPort.Now<earliestCheck || InventoryPort.Now<equipAfter || !InventoryPort.ReadyToEquip())return;
#endif
                        if (!CanReturn(current,set) ||
                            !Matches(before.Set, before.Job, false)) { Halt("套装已变化，未覆盖玩家选择"); return; }
                        SendEquip(true,true);
                        return;
                    case ActionStep.Restoring:
                        if (current != before.Job || set != before.Set)
                        { RetryEquip(true,current,set);return; }
                        sourceChanged=true;
                        if(!OriginalWorn())return;
                        Pending = false;
                        Restored = true;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                        if(attempts==1)slowEquip=false;
                        equipAfter=NextEquip(InventoryPort.Now);
#endif
                        phase = ActionStep.Idle;
                        return;
                }
            }
            catch (Exception ex)
            {
                if (phase is ActionStep.Checking or ActionStep.Reviewing) Return("开箱前检查失败");
                else Halt($"物品操作异常（{ex.GetType().Name}），请核对职业和箱子");
            }
        }
        internal void DetachForReview()
        {
            cancelled=true;
            unspent=null;
            if(Running)Halt("已切换角色，请核对原穿戴与装备箱。");
        }

        internal void Stop()
        {
            Cancel();
            // Never change jobs underneath an unresolved box use. No duplicate dispatch on unload.
            if (phase is ActionStep.Changing or ActionStep.Using) Tick();
            if (phase == ActionStep.Returning) Tick();
            if (phase == ActionStep.Restoring) Tick();
            if (Running) Halt("中断前未确认结果，请核对箱子和套装");
        }
    }
#endif


    internal enum DutyStep { Waiting, Sent, Observed, Blocked }
    internal enum DutyVote { Need, Greed, Pass }
    internal readonly record struct DutyDrop(uint ChestId, uint Index, uint ItemId, int Count,
        bool CanNeed, bool CanGreed, bool Rolled, bool Awarded, DutyVote? LocalVote = null)
    {
        internal bool IsCoffer => ItemId is >= 30137 and <= 30141;
        internal bool Valid => ChestId is not (0 or 0xE0000000) && Index <= 255 && ItemId != 0 && Count > 0;
        internal bool Allows(DutyVote vote) => Valid && IsCoffer && !Rolled && !Awarded && LocalVote == null &&
            (vote == DutyVote.Need && CanNeed || vote == DutyVote.Greed && CanGreed || vote == DutyVote.Pass);
    }

    // One instance belongs to one character and one run, even after a failed attempt.
    internal sealed class DutyPort
    {
        internal const uint FinderId = 725;
        internal enum QueueView { Unknown, Idle, Pending, Ready, Accepted, Here, Other }
        internal readonly record struct Chest(uint Id, Vector3 Position, bool Reachable);
        internal enum WindowStep { Wait, OpenWindow, SelectItem, Click, Invalid }
        internal interface IHost
        {
            long Now { get; }
            Roster Party();
            bool Ready { get; }
            bool Done { get; }
            QueueView QueueState();
            bool Request();
            bool Accept();
            IGame Movement { get; }
            Vector3? ChestStart => null;
            Chest[]? Chests();
            bool Interact(uint chest);
            DutyDrop[]? Loot();
            IDisposable? WatchLoot(Action<Notice> sink) => null;
            string RollDetails => string.Empty;
            WindowStep Inspect(DutyDrop drop, DutyVote vote);
            bool Dispatch(WindowStep step, DutyDrop drop, DutyVote vote);
            void Exit();
        }

        private readonly IHost host;
        private readonly ulong self, leader;
        private readonly Roster expected;
        private bool queued, accepted, completed, stopped;
        private long queueDeadline, acceptDeadline;
        internal string Reason { get; private set; } = string.Empty;
        internal bool IsLeader => self != 0 && self == leader;

#if !BOZJA_CHECKS
        internal DutyPort(ulong self, ulong leader, ulong[] members)
            : this(self, leader, members, new NativeDuty()) { }
#endif
        internal DutyPort(ulong self, ulong leader, ulong[] members, IHost host)
        {
            this.self = self;
            this.leader = leader;
            this.host = host;
            ulong Read(int i) => i < members.Length ? members[i] : 0;
            expected = new(0, self, members.Length, Read(0), Read(1), Read(2), Read(3),
                Read(4), Read(5), Read(6), Read(7), leader);
            if (!expected.Valid || !expected.Contains(leader))
                Block("预组名单不完整或身份重复");
        }

        private bool SameParty(bool forExit = false)
        {
            if (stopped) return false;
            var party = host.Party();
            if (party.Leader == leader && party.SameParty(expected)) return true;
            // Once all peers have authorized exit, a departing teammate can disappear
            // before this client sends its own exit. Never admit a new member or actor.
            if (forExit && firstClean != 0 && party.Self == self && party.Zone == Territory &&
                party.Count >= 0 && party.Count < expected.Count)
            {
                if (party.Count <= 1 && (party.First == 0 || party.First == self)) return true;
                if (party.Valid && party.Contains(party.Leader))
                {
                    bool subset = true;
                    for (int i = 0; i < party.Count; i++)
                        if (!expected.Contains(party[i])) subset = false;
                    if (subset) return true;
                }
            }
            Block("角色、队长或预组名单变化");
            return false;
        }

        private DutyStep Report(DutyStep status, string why)
        {
            Reason = why;
            return status;
        }

        private DutyStep Block(string why)
        {
            stopped = true;
            StopWatching();
            if (!ReleaseRoute()) why += "，请检查移动";
            return Report(DutyStep.Blocked, why);
        }

        private DutyStep Wait(long deadline, string text) => host.Now >= deadline
            ? Block(text + "超时，已停止") : Report(DutyStep.Waiting, text);

        internal void Stop() => Block("本轮已停止");

        internal DutyStep Queue()
        {
            if (stopped) return DutyStep.Blocked;
            if (!IsLeader || completed) return Block("仅本轮队长可在副本外报名");
            if (queueDeadline == 0) queueDeadline = host.Now + 15_000;
            if (!host.Ready) return Wait(queueDeadline, "等待角色就绪");
            if (!SameParty()) return DutyStep.Blocked;
            var state = host.QueueState();
            if (state == QueueView.Unknown) return Wait(queueDeadline, "等待排队状态");
            if (queued)
            {
                if (state == QueueView.Other) return Block("排队目标或设置不符");
                if (state == QueueView.Idle) return Wait(queueDeadline, "等待报名回执");
                return Report(DutyStep.Observed, "已确认本轮排队");
            }
            if (state != QueueView.Idle) return Block("已在副本中或另有排队，保留原申请");
            if (host.Now >= queueDeadline) return Block("报名等待超时");
            queued = true;
            queueDeadline = host.Now + 15_000;
            return host.Request() ? Report(DutyStep.Sent, "已提交解除限制申请") : Block("申请未获客户端确认");
        }

        internal DutyStep Accept()
        {
            if (stopped) return DutyStep.Blocked;
            if (completed || IsLeader && !queued) return Block("缺少本轮报名");
            if (acceptDeadline == 0) acceptDeadline = host.Now + 90_000;
            if (!host.Ready) return Wait(acceptDeadline, "等待角色就绪");
            var state = host.QueueState();
            if (state == QueueView.Other) return Block("任务、解除限制或分配方式不符");
            if (!SameParty()) return DutyStep.Blocked;
            if (state == QueueView.Here)
                return Report(DutyStep.Observed, "已进入博兹雅堡垒追忆战");
            if (state == QueueView.Accepted)
            {
                accepted = true;
                return Report(DutyStep.Observed, "已确认参加，等待进入副本");
            }
            if (accepted) return Wait(acceptDeadline, "等待确认回执");
            if (state != QueueView.Ready) return Wait(acceptDeadline, "等待本轮任务确认");
            if (host.Now >= acceptDeadline) return Block("确认参加超时");
            accepted = true;
            return host.Accept() ? Report(DutyStep.Sent, "已提交参加确认") : Block("确认未获客户端受理");
        }

        // The callback only stores copied scalars. Consume them on this duty's framework thread.
        internal enum NoticeKind { Item, Result, Winner, Positive }
        internal readonly record struct Notice(NoticeKind Kind, uint Chest, uint Slot, uint Item,
            uint Count, uint Code, bool Personal=false);
        private readonly Queue<(long Order,Notice Event)> notices = new();
        private readonly Dictionary<(uint Chest,uint Index),(long Order,uint Item,uint Count)> announced = [];
        private readonly HashSet<(uint Chest,uint Index)> awardSlots = [];
        private IDisposable? subscription;
        private bool listening, closed, overflow;
        private long lastNotice;
        private int positives, denied;
        private long Cursor() { lock(notices) return lastNotice; }
        private void Enqueue(Notice n)
        {
            lock(notices)
            {
                if (!listening || closed) return;
                if (notices.Count>=128) { overflow=true; return; }
                notices.Enqueue((++lastNotice,n));
            }
        }
        internal void WatchDrops()
        {
            lock(notices)
            {
                if (closed || listening || stopped || !completed) return;
                listening=true;
            }
            IDisposable? start=null;
            try { start=host.WatchLoot(Enqueue); }
            catch(Exception ex) { ChestTrace("loot-watch="+ex.GetType().Name); }
            lock(notices)
            {
                if (!closed && start!=null) { subscription=start; start=null; }
                else { listening=false; notices.Clear(); }
            }
            start?.Dispose();
            ChestTrace($"loot-watch={listening}");
        }
        internal void StopWatching()
        {
            IDisposable? end;
            lock(notices)
            {
                closed=true;
                listening=false;
                end=subscription;
                subscription=null;
            }
            end?.Dispose();
        }

        internal bool VerifyNoDemand(int mask)
        {
            denied=mask;
            if ((mask&positives)==0) return true;
            Block("无需求部位出现实际投点或分配，请核对"); return false;
        }

        private bool ReadNotices()
        {
            for (;;)
            {
                (long Order,Notice Event) entry;
                bool lost;
                lock(notices)
                {
                    lost=overflow;
                    if (!notices.TryDequeue(out entry) && !lost) break;
                }
                if(lost) { Block("战利品回执过多，请核对"); return false; }
                var n=entry.Event;
                var key=(n.Chest,n.Slot);
                if(n.Kind==NoticeKind.Positive)
                {
                    if(n.Item is >=30137 and <=30141) positives|=1<<(int)(n.Item-30137);
                    continue;
                }
                if (n.Chest is 0 or 0xE0000000 || n.Slot>255) continue;
                if(n.Kind==NoticeKind.Winner)
                {
                    if(n.Code is not (0 or 0xE0000000)) awardSlots.Add(key);
                    continue;
                }
                if(n.Kind==NoticeKind.Item)
                {
                    if(announced.TryGetValue(key,out var prior) && (prior.Item!=n.Item || prior.Count!=n.Count))
                    { Block("回执中战利品格已变更"); return false; }
                    if(n.Item is <30137 or >30141) continue;
                    if(n.Count!=1 || n.Personal)
                    { Block("装备箱回执数量或归属不符"); return false; }
                    if(n.Code is 1 or 2) positives|=1<<(int)(n.Item-30137);
                    if(n.Code==0)announced.TryAdd(key,(entry.Order,n.Item,n.Count));
                    if(n.Code!=5)continue;
                }
                if(!seen.TryGetValue(key,out var live) || live.Item is <30137 or >30141) continue;
                if(n.Code is 0 or 1) positives|=1<<(int)(live.Item-30137);
                if(!submitted.TryGetValue(key,out var request) || request.Vote!=DutyVote.Pass) continue;
                if(n.Kind==NoticeKind.Result && n.Code!=4 || observed.TryGetValue(key,out var actual) && actual!=DutyVote.Pass)
                { Block($"物品 {live.Item} 格 {key.Slot} 放弃与实际投点不符"); return false; }
                // Result carries the local choice and slot, but no item id or count.
                // Require an earlier matching Item, the exact live slot and a later result.
                if(!announced.TryGetValue(key,out var item) || item.Order>request.Cursor ||
                    entry.Order<=request.Cursor || host.Now>=request.Deadline ||
                    live.Item!=item.Item || live.Count!=1 || item.Count!=1) continue;
                if(observed.TryAdd(key,DutyVote.Pass))
                    ChestTrace($"roll-observed=Pass source=TreeTools.{n.Kind} chest={key.Chest} index={key.Slot} item={live.Item} count=1");
            }
            if(announced.Count>16 || awardSlots.Count>16)
            { Block("战利品回执数量异常"); return false; }
            foreach(var (key,item) in announced)
                if(seen.TryGetValue(key,out var priorLive) && (priorLive.Item!=item.Item || priorLive.Count!=item.Count))
                { Block("战利品回执与本轮清单不符"); return false; }
            foreach(var key in awardSlots)
                if(seen.TryGetValue(key,out var winner) && winner.Item is >=30137 and <=30141)
                    positives|=1<<(int)(winner.Item-30137);
            return VerifyNoDemand(denied);
        }

        private readonly HashSet<uint> chests = [];
        private readonly HashSet<uint> opened = [];
        private readonly Dictionary<(uint Chest, uint Index), (DutyVote Vote, long Deadline, long Cursor)> submitted = [];
        private readonly Dictionary<(uint Chest, uint Index), DutyVote> observed = [];
        private readonly Dictionary<(uint Chest, uint Index), (uint Item, int Count)> seen = [];
        private long settleDeadline, firstClean, chestDeadline, exitDeadline, freeRouteDeadline;
        private uint pendingChest, walkingTo;
        private Vector3? route, routeStart;
        private bool leaving;
        internal bool Leaving => leaving;
        private static int routeNumber = Random.Shared.Next(8192);
        internal int ChestCount => chests.Count;
        internal bool SawLoot => seen.Count > 0;
        internal bool SawCoffer { get; private set; }
        internal bool Stopped => stopped;
        internal bool AwaitingRegistration => !accepted && !queued && host.QueueState()==QueueView.Idle;

        // The callback itself never touches a game object. Verify territory and the
        // game director independently on the next framework update before acting.
        internal void Completed()
        {
            if (stopped || completed) return;
            completed = true;
            settleDeadline = host.Now + 300_000;
        }

        private bool CanSettle(bool forExit = false)
        {
            if (stopped || leaving) return false;
            if (!completed) { Block("未收到本轮通关事件"); return false; }
            if (host.Now >= settleDeadline) { Block("等待战利品结算超时"); return false; }
            if (!host.Ready || !host.Done)
            {
                firstClean = 0;
                if (walkingTo != 0) Block("移动中角色或副本状态变化");
                else Report(DutyStep.Waiting, "等待副本结算就绪");
                return false;
            }
            return SameParty(forExit);
        }

        internal DutyDrop[]? ReadLoot() => ReadLootFor(false);

        private DutyDrop[]? ReadLootFor(bool forExit)
        {
            if (!CanSettle(forExit)) return null;
            var result = host.Loot();
            if (result == null)
            {
                firstClean = 0;
                if (walkingTo != 0) Block("战利品列表读失，停止宝箱移动");
                else Report(DutyStep.Waiting, "战利品列表暂不可读");
                return null;
            }
            // Awarded slots from a previous duty can survive the loading screen.
            // Only an observed live slot or a chest from this run can attest an award.
            if (Array.Exists(result, x => x.Awarded && !chests.Contains(x.ChestId) &&
                !seen.ContainsKey((x.ChestId, x.Index))))
                result = Array.FindAll(result, x => !x.Awarded || chests.Contains(x.ChestId) ||
                    seen.ContainsKey((x.ChestId, x.Index)));
            var current = new HashSet<(uint Chest, uint Index)>();
            foreach (var drop in result)
            {
                var key = (drop.ChestId, drop.Index);
                if (!drop.Valid || !current.Add(key) ||
                    seen.TryGetValue(key, out var previous) && previous != (drop.ItemId, drop.Count))
                {
                    Block("战利品槽位或物品身份不明");
                    return null;
                }
                if (seen.TryAdd(key, (drop.ItemId, drop.Count)))
                {
                    firstClean = 0;
                    ChestTrace($"slot chest={drop.ChestId:X8} index={drop.Index} item={drop.ItemId} count={drop.Count}");
                }
                if (!drop.Awarded) firstClean = 0;
                if (drop.IsCoffer && !drop.Awarded && !ObserveVote(drop)) return null;
                SawCoffer |= drop.IsCoffer;
                chests.Add(drop.ChestId);
                opened.Add(drop.ChestId);
                if (pendingChest == drop.ChestId) pendingChest = 0;
                if (walkingTo == drop.ChestId && !ReleaseRoute())
                {
                    Block("宝箱已由他人开启，原路线无法确认");
                    return null;
                }
            }
            return ReadNotices() ? result : null;
        }

        private static void ChestTrace(string detail)
        {
#if !BOZJA_CHECKS
            try { DebugOutput.Info($"[BozjaDuo {Revision}] {detail}"); }
            catch (Exception) { }
#endif
        }

        // walkingTo tracks the one request. route only grants permission to stop it.
        // As on the opening walk, accept the exact local start once, never an arbitrary suffix.
        private bool CheckChestRoute(IGame game, Vector3 mark)
        {
            var start = routeStart;
            route = routeStart = null;
            if (game.PendingRoute) return false;
            var path = game.CurrentPath;
            if (path is { Count: 0 }) return true; // Natural completion. Wait for actual reachability.
            if (start is { } from && path is [var first, var last] && first == from && last == mark)
                routeStart = from;
            else if (path is not [var only] || only != mark) return false;
            route = mark;
            return true;
        }

        private bool ReleaseRoute()
        {
            walkingTo = 0;
            if (route is not { } mark) { routeStart = null; return true; }
            try
            {
                var game = host.Movement;
                if (!CheckChestRoute(game, mark)) return false;
                if (route == null) return true;
                route = routeStart = null;
                if (game.PendingRoute) return false;
                game.Stop();
                return game.CurrentPath is { Count: 0 };
            }
            catch { route = routeStart = null; return false; }
        }

        private DutyStep WalkTo(Chest chest)
        {
            var game = host.Movement;
            if (walkingTo == 0)
            {
                var target = chest.Position;
                if (!float.IsFinite(target.X) || !float.IsFinite(target.Y) || !float.IsFinite(target.Z) ||
                    Vector3.DistanceSquared(Center, target) > 30 * 30)
                    return Block("宝箱位置不在场内");
                if (stopped) return DutyStep.Blocked;
                // Victory can overlap the final combat route. A busy provider doesn't
                // authorize stopping it, nor should a single busy frame lose the loot.
                if (freeRouteDeadline == 0) freeRouteDeadline = Math.Min(settleDeadline, host.Now + 15_000);
                if (host.Now >= freeRouteDeadline || !game.CanWalk)
                    return Wait(freeRouteDeadline, "等待战斗寻路结束后靠近宝箱");
                if (!CanSettle()) return stopped ? DutyStep.Blocked : DutyStep.Waiting;
                target.Y = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(target.Y)
                    + 1 + (Interlocked.Increment(ref routeNumber) & 8191));
                chestDeadline = host.Now + 15_000;
                var start = host.ChestStart;
                if (stopped) return DutyStep.Blocked;
                game.Walk(target);
                freeRouteDeadline = 0;
                walkingTo = chest.Id;
                routeStart = start;
                route = target;
                ChestTrace($"walk chest={chest.Id:X8} xz=({target.X:F2},{target.Z:F2})");
            }
            if (route is { } mark && !CheckChestRoute(game, mark))
                ChestTrace($"observe-only chest={chest.Id:X8}");
            if (stopped) return Block("本轮已中止");
            return Wait(chestDeadline, "正在靠近通关宝箱");
        }

        // Call repeatedly while collecting, even when other drops are being processed.
        internal DutyStep OpenChest()
        {
            if (stopped || leaving) return DutyStep.Blocked;
            var loot = ReadLoot();
            if (loot == null) return stopped ? DutyStep.Blocked : DutyStep.Waiting;
            if (!IsLeader) return SawCoffer ? Report(DutyStep.Observed, "战利品已出现")
                : Wait(settleDeadline, "等待队长开箱");
            var list = host.Chests();
            if (list == null) return walkingTo != 0 ? Block("宝箱状态变化，已停止移动")
                : Wait(settleDeadline, "等待通关宝箱");
            Chest? next = null;
            foreach (var chest in list)
            {
                chests.Add(chest.Id);
                if (opened.Contains(chest.Id)) return Wait(settleDeadline, "等待宝箱状态同步");
                if (walkingTo != 0 && chest.Id != walkingTo) continue;
                if (next == null || (!next.Value.Reachable && chest.Reachable)) next = chest;
            }
            if (next == null && walkingTo != 0 && !ReleaseRoute()) return Block("无法确认宝箱路线归还");
            if (pendingChest != 0) return Wait(chestDeadline, "等待宝箱分配列表");
            if (next is not { } target)
                return SawCoffer && list.Length == 0 && chests.IsSubsetOf(opened) ? Report(DutyStep.Observed, "已看到装备箱，无待开宝箱")
                    : Wait(settleDeadline, "等待通关宝箱出现");
            firstClean = 0;
            if (!target.Reachable) return WalkTo(target);
            if (walkingTo != 0)
            {
                var game = host.Movement;
                if (route is { } mark) CheckChestRoute(game, mark);
                if (route == null && !game.CanWalk)
                    return Wait(chestDeadline, "已到达宝箱附近，等待导航空闲");
            }
            if (!ReleaseRoute()) return Block("无法确认宝箱路线归还");
            if (!CanSettle()) return stopped ? DutyStep.Blocked : DutyStep.Waiting;
            pendingChest = target.Id;
            ChestTrace($"interact chest={target.Id:X8}");
            chestDeadline = host.Now + 15_000;
            return host.Interact(target.Id) ? Report(DutyStep.Sent, "已尝试开启通关宝箱")
                : Block("无法确认宝箱交互，请检查现场");
        }

        // Historical local votes prevent a second click after a transient UI regression.
        // Only a fresh live slot is eligible for a team receipt. Neither proves delivery.
        internal DutyVote? ObservedVote(DutyDrop drop)
        {
            var key = (drop.ChestId, drop.Index);
            return seen.TryGetValue(key, out var identity) && identity == (drop.ItemId, drop.Count) &&
                observed.TryGetValue(key, out var vote) ? vote : null;
        }

        // The last vote can disappear before the next 175 ms settlement tick.
        // Only sample an unresolved request. Never dispatch or change a chest route here.
        internal void SampleVotes()
        {
            if (stopped || leaving || !completed || route != null) return;
            foreach (var pending in submitted)
            {
                if (observed.ContainsKey(pending.Key) || host.Now >= pending.Value.Deadline) continue;
                ReadLootFor(false);
                return;
            }
        }

        private bool ObserveVote(DutyDrop drop)
        {
            var key = (drop.ChestId, drop.Index);
            bool sent = submitted.TryGetValue(key, out var request);
            if (drop.LocalVote is not { } actual)
            {
                if (!sent || observed.ContainsKey(key) || host.Now < request.Deadline) return true;
                Block($"物品 {drop.ItemId} 箱 {drop.ChestId} 格 {drop.Index} 投点 {request.Vote} 未确认，请手动核对");
                return false;
            }
            if (ObservedVote(drop) == actual) return true;
            observed[key] = actual;
#if !BOZJA_CHECKS
            try
            {
                string source = sent ? request.Vote.ToString() : "external";
                DebugOutput.Info($"[BozjaDuo {Revision}] roll-observed={actual} requested={source} " +
                    $"chest={drop.ChestId} index={drop.Index} item={drop.ItemId} count={drop.Count}");
            }
            catch { }
#endif
            if (!sent || actual == request.Vote) return true;
            Block($"物品 {drop.ItemId} 箱 {drop.ChestId} 格 {drop.Index} 请求 {request.Vote}，实际 {actual}，请手动核对");
            return false;
        }

        private (uint Chest, uint Index)? activeRoll;
        private bool askedWindow, askedSelect;
        private long rollDeadline;

        internal DutyStep Roll(DutyDrop drop, DutyVote vote)
        {
            if (stopped || leaving) return DutyStep.Blocked;
            var list = ReadLoot();
            if (list == null) return stopped ? DutyStep.Blocked : DutyStep.Waiting;
            DutyDrop? found = null;
            foreach (var d in list)
                if (d.ChestId == drop.ChestId && d.Index == drop.Index && d.ItemId == drop.ItemId && d.Count == drop.Count)
                    found = d;
            if (found is not { } current) return Report(DutyStep.Waiting, "该掉落已不在列表，请核对入包");
            if (current.Awarded) return Report(DutyStep.Observed, "该掉落已结算，请核对入包");
            if (current.LocalVote is { } actual) return Report(DutyStep.Observed, $"该掉落已投 {actual}");
            var key = (current.ChestId, current.Index);
            if (submitted.TryGetValue(key, out var prior))
                return Wait(prior.Deadline, $"等待物品 {current.ItemId} 格 {current.Index} 投点 {prior.Vote} 回执");
            if (current.Rolled || observed.ContainsKey(key))
                return Wait(settleDeadline, "等待已操作条目的投点结果");
            if (!current.Allows(vote)) return Block("物品或可投选项不匹配");
            if (activeRoll != key)
            {
                activeRoll = key;
                askedWindow = askedSelect = false;
                rollDeadline = host.Now + 10_000;
            }
            if (host.Now >= rollDeadline)
                return Block($"物品 {current.ItemId} 格 {current.Index} {vote} 窗口确认超时 {host.RollDetails}");
            var step = host.Inspect(current, vote);
            if(step==WindowStep.Wait && vote==DutyVote.Need && current.CanGreed &&
                host.Inspect(current,DutyVote.Greed)==WindowStep.Click)
            {
                vote=DutyVote.Greed;
                step=WindowStep.Click;
            }
            switch (step)
            {
                case WindowStep.Wait: return Wait(rollDeadline, "等待战利品窗口");
                case WindowStep.OpenWindow:
                    if (askedWindow) return Wait(rollDeadline, "等待战利品窗口展开");
                    askedWindow = true;
                    break;
                case WindowStep.SelectItem:
                    if (askedSelect) return Wait(rollDeadline, "等待战利品选中回读");
                    askedSelect = true;
                    break;
                case WindowStep.Click:
                    submitted.Add(key, (vote, host.Now + 12_000, Cursor()));
                    break;
                default: return Block("战利品条目不唯一或按钮不可用");
            }
            if (!CanSettle()) return Block("投点前副本状态变化");
            if (!host.Dispatch(step, current, vote)) return Block("战利品窗口已变化，未重试");
            if (step != WindowStep.Click) return Wait(rollDeadline, "等待战利品界面更新");
            activeRoll = null;
            return Report(DutyStep.Sent, $"已提交物品 {current.ItemId} 格 {current.Index} 投点 {vote}，等待确认");
        }

        // Caller also verifies the recipient's inventory and all peer receipts.
        internal DutyStep Leave(int verifiedCoffers=-1)
        {
            if (stopped) return DutyStep.Blocked;
            if (leaving)
            {
                if (host.Ready && host.QueueState() == QueueView.Idle && host.Party().Self == self)
                    return Report(DutyStep.Observed, "已离开副本");
                return Wait(exitDeadline, "等待退出副本");
            }
            var list = ReadLootFor(true);
            if (list == null) return stopped ? DutyStep.Blocked : DutyStep.Waiting;
            if (verifiedCoffers>=0 && verifiedCoffers!=seen.Values.Count(x=>x.Item is >=30137 and <=30141))
                return Block("装备箱清单已变化，无法确认全部入包");
            var outstanding = host.Chests();
            if (outstanding != null) foreach (var chest in outstanding) chests.Add(chest.Id);
            if (pendingChest != 0 || walkingTo != 0 || !SawCoffer ||
                !chests.IsSubsetOf(opened) || outstanding is not { Length: 0 })
            {
                firstClean = 0;
                return Wait(settleDeadline, "仍有宝箱未确认");
            }
            foreach (var drop in list)
                if (!drop.Awarded) return Wait(settleDeadline, "战利品尚未分配完毕");
            if (firstClean == 0) firstClean = host.Now;
            if (host.Now - firstClean < 1500) return Wait(settleDeadline, "等待战利品结算稳定");
            if (!CanSettle(true)) return stopped ? DutyStep.Blocked : DutyStep.Waiting;
            StopWatching();
            if(!ReadNotices())return DutyStep.Blocked;
            leaving = true;
            exitDeadline = host.Now + 30_000;
            host.Exit();
            return Report(DutyStep.Sent, "已申请退出副本");
        }
#if !BOZJA_CHECKS
        internal static bool LeaveReset(ulong actor)
        {
            var n=new NativeDuty();
            if (!n.Ready || GameState.IsDutyCompleted || n.Party().Self!=actor ||
                n.QueueState()!=QueueView.Here || !DService.Instance().DutyState.IsDutyStarted) return false;
            foreach(var obj in DalamudServices.ObjectTable)
            {
                if(obj is not IBattleNPC npc || !npc.IsValid() || npc.ObjectKind!=ObjectKind.BattleNpc ||
                    !Boss(npc.DataID,npc.NameID,npc.IsTargetable,!npc.IsDead && npc.CurrentHp>0) ||
                    npc.CurrentHp!=npc.MaxHp) continue;
                if (!n.Ready || GameState.IsDutyCompleted || GameState.ContentFinderCondition!=FinderId ||
                    !npc.IsTargetable || npc.CurrentHp!=npc.MaxHp) return false;
                n.Exit();
                return true;
            }
            return false;
        }
        private sealed unsafe class NativeDuty : IHost
        {
            public long Now => Environment.TickCount64;
            public Roster Party() => Game.Party();
            public IGame Movement { get; } = new Game();
            public Vector3? ChestStart => DalamudServices.ObjectTable.LocalPlayer?.Position;
            private bool NearChest(Vector3 position) => ChestStart is { } here &&
                Vector3.DistanceSquared(here, position) <= 2.25f;

            public bool Ready
            {
                get
                {
                    var c = DalamudServices.Condition;
                    var p = DalamudServices.ObjectTable.LocalPlayer;
                    return DalamudServices.Framework.IsInFrameworkUpdateThread &&
                        DalamudServices.ClientState.IsLoggedIn && DalamudServices.PlayerState.IsLoaded &&
                        p != null && p.IsValid() && !p.IsDead && p.CurrentHp > 0 &&
                        !c[ConditionFlag.BetweenAreas] && !c[ConditionFlag.BetweenAreas51] &&
                        !c[ConditionFlag.InCombat] && !c[ConditionFlag.WatchingCutscene] &&
                        !c[ConditionFlag.OccupiedInCutSceneEvent] && !c[ConditionFlag.DutyRecorderPlayback];
                }
            }

            public bool Done => Here && GameState.IsDutyCompleted;
            private static bool Here => DalamudServices.ClientState.TerritoryType == Territory &&
                GameState.ContentFinderCondition == FinderId;

            public QueueView QueueState()
            {
                if (Here) return QueueView.Here;
                if (GameState.ContentFinderCondition != 0) return QueueView.Other;
                if (DalamudServices.Condition[ConditionFlag.BoundByDuty]) return QueueView.Unknown;
                if (!BzQueue.TryGetQueueInfo(out var q)) return QueueView.Unknown;
                switch (q->QueueState)
                {
                    case BzQueueState.None: return QueueView.Idle;
                    case BzQueueState.Pending:
                    case BzQueueState.Queued:
                        return BzQueue.MatchesRegularDutyQueue(q, FinderId) ? QueueView.Pending : QueueView.Unknown;
                    case BzQueueState.Ready:
                    case BzQueueState.Accepted:
                        if (!BzQueue.IsPoppedRegularDuty(q, FinderId, true) ||
                            q->PoppedContentIsLevelSync || q->PoppedContentIsInProgress ||
                            q->PoppedContentIsMinimalIL || q->PoppedContentIsExplorerMode ||
                            q->PoppedContentLootRule != BzFinder.LootRule.Normal)
                            return QueueView.Other;
                        return q->QueueState == BzQueueState.Ready ? QueueView.Ready : QueueView.Accepted;
                    case BzQueueState.InContent: return QueueView.Unknown;
                    default: return QueueView.Other;
                }
            }

            public bool Request() => BzQueue.IsQueueIdle() &&
                BzQueue.RequestDutyNormal(FinderId, unrestrictedParty: true);
            public bool Accept() => QueueState() == QueueView.Ready &&
                BzQueue.TryCommence(FinderId, requireUnrestrictedParty: true);

            public Chest[]? Chests()
            {
                if (!Done) return null;
                List<Chest> list = [];
                foreach (var obj in DalamudServices.ObjectTable)
                {
                    if (obj == null || !obj.IsValid() || obj.ObjectKind != ObjectKind.Treasure) continue;
                    var box = (FFXIVClientStructs.FFXIV.Client.Game.Object.Treasure*)obj.ToStruct();
                    if (box == null || box->EntityId != obj.EntityID || obj.EntityID is 0 or 0xE0000000) return null;
                    if (box->State != FFXIVClientStructs.FFXIV.Client.Game.Object.Treasure.TreasureState.Unopened)
                        continue;
                    if (!obj.IsTargetable) return null;
                    list.Add(new(obj.EntityID, obj.Position, NearChest(obj.Position) && obj.IsReachable()));
                }
                return list.ToArray();
            }

            public bool Interact(uint id)
            {
                if (!Done || !Ready) return false;
                foreach (var obj in DalamudServices.ObjectTable)
                {
                    if (obj == null || !obj.IsValid() || obj.ObjectKind != ObjectKind.Treasure ||
                        obj.EntityID != id || !obj.IsTargetable || !NearChest(obj.Position) || !obj.IsReachable()) continue;
                    var box = (FFXIVClientStructs.FFXIV.Client.Game.Object.Treasure*)obj.ToStruct();
                    return box != null && box->EntityId == id &&
                        box->State == FFXIVClientStructs.FFXIV.Client.Game.Object.Treasure.TreasureState.Unopened &&
                        obj.Interact();
                }
                return false;
            }

            public DutyDrop[]? Loot()
            {
                var loot = BzDrop.Instance();
                if (loot == null) return null;
                List<DutyDrop> list = [];
                foreach (ref readonly var slot in loot->Items)
                {
                    if (slot.ItemId == 0 || slot.ItemCount == 0) continue;
                    if (slot.ChestObjectId is 0 or 0xE0000000 || slot.ChestItemIndex > 255) return null;
                    bool awarded = slot.RollResult == BzResult.Awarded;
                    bool rolled = slot.RollState == BzRoll.Rolled ||
                        slot.RollResult is BzResult.Needed or BzResult.Greeded or BzResult.Passed;
                    if (!awarded && !rolled && (slot.LootMode != BzMode.Normal ||
                        slot.RollState is not (BzRoll.UpToNeed or BzRoll.UpToGreed or BzRoll.UpToPass)))
                        return null;
                    DutyVote? local = slot.RollResult switch
                    {
                        BzResult.Needed when slot.RollValue is >= 1 and <= 99 => DutyVote.Need,
                        BzResult.Greeded when slot.RollValue is >= 1 and <= 99 => DutyVote.Greed,
                        BzResult.Passed => DutyVote.Pass,
                        _ => null
                    };
                    list.Add(new(slot.ChestObjectId, slot.ChestItemIndex, slot.ItemId, slot.ItemCount,
                        slot.RollState == BzRoll.UpToNeed, slot.RollState is BzRoll.UpToNeed or BzRoll.UpToGreed,
                        rolled, awarded, local));
                }
                return list.ToArray();
            }

            public IDisposable? WatchLoot(Action<Notice> sink)
            {
                var observer = new TreeTools.LootRollObserver(n =>
                {
                    switch(n.Kind)
                    {
                        case TreeTools.LootRollNoticeKind.Item:
                            sink(new(NoticeKind.Item,n.ChestID,n.ChestItemIndex,n.ItemID,n.Count,n.RollResult,
                                n.IsPersonal || (n.Flags & TreeTools.LootRollObserver.PERSONAL_LOOT_ITEM_FLAG)!=0));
                            break;
                        case TreeTools.LootRollNoticeKind.Result:
                            sink(new(NoticeKind.Result,n.ChestID,n.ChestItemIndex,0,0,n.Code));
                            break;
                        case TreeTools.LootRollNoticeKind.SlotAward:
                            sink(new(NoticeKind.Winner,n.ChestID,n.ChestItemIndex,0,0,n.ActorID));
                            break;
                        case TreeTools.LootRollNoticeKind.Score:
                        case TreeTools.LootRollNoticeKind.Award:
                            if(n.ItemID is >=30137 and <=30141)
                                sink(new(NoticeKind.Positive,0,0,n.ItemID,n.Count,0));
                            break;
                    }
                });
                if(observer.IsSupported)return observer;
                observer.Dispose();
                return null;
            }

            public void Exit() => BzExit.Leave();

            // CN 7.58 NeedGreed. Use the same OmenTools component event used by the
            // public loot UI, with the live loot identity and selection rechecked in Dispatch.
            private BzGui.AtkComponentNode* FindButton(BzWindow* window, DutyVote vote)
            {
                uint wanted=vote switch {DutyVote.Need=>13u, DutyVote.Greed=>14u, _=>16u};
                string label=vote switch {DutyVote.Need=>"需求", DutyVote.Greed=>"贪婪", _=>"放弃"};
                var button=window->AtkUnitBase.GetComponentButtonById(wanted);
                if(button==null || button->OwnerNode==null)
                {RollDetails+=$" 按钮{wanted}未加载";return null;}
                var owner=button->OwnerNode;
                string text=button->ButtonTextNode==null?"":button->ButtonTextNode->NodeText.ToString();
                RollDetails+=$" 按钮{wanted} {text} 可选={button->IsEnabled} 可见={owner->AtkResNode.IsVisible()}";
                if(owner->AtkResNode.NodeId!=wanted || !button->IsEnabled || !owner->AtkResNode.IsVisible() ||
                    text.Length!=0 && !text.Contains(label,StringComparison.Ordinal))return null;
                return owner;
            }

            public string RollDetails { get; private set; } = string.Empty;
            public WindowStep Inspect(DutyDrop drop, DutyVote vote) =>
                Resolve(drop, vote, out _, out _, out _, out _);

            private WindowStep Resolve(DutyDrop drop, DutyVote vote, out BzWindow* window,
                out BzGui.AtkUnitBase* notification, out int index, out BzGui.AtkComponentNode* button)
            {
                window = null;
                notification = null;
                button = null;
                index = -1;
                RollDetails = "等待战利品列表或窗口";
                if (!Ready || !Done || !drop.Allows(vote)) return WindowStep.Invalid;
                var list = Loot();
                if (list == null) return WindowStep.Wait;
                if (Array.IndexOf(list, drop) < 0) return WindowStep.Invalid;
                if (!BzAddon.TryGetByName("NeedGreed", out window) || !window->IsVisible)
                    return BzAddon.TryGetByName("_Notification", out notification) && notification->IsReady
                        ? WindowStep.OpenWindow : WindowStep.Wait;
                if (!window->IsReady || window->NumItems < 1 || window->NumItems > window->Items.Length)
                    return WindowStep.Wait;
                var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentLoot.Instance();
                var loot = BzDrop.Instance();
                if (agent == null || loot == null) return WindowStep.Wait;
                int slot = -1;
                for (int i = 0; i < loot->Items.Length; ++i)
                {
                    ref readonly var s = ref loot->Items[i];
                    if (s.ChestObjectId != drop.ChestId || s.ChestItemIndex != drop.Index ||
                        s.ItemId != drop.ItemId || s.ItemCount != drop.Count) continue;
                    if (slot != -1) return WindowStep.Invalid;
                    slot = i;
                }
                if (slot < 0) return WindowStep.Wait;
                for (int i = 0; i < window->NumItems; i++)
                {
                    ref readonly var item = ref window->Items[i];
                    // Count and unrolled status come from the exact live Loot slot above.
                    // In the CN window, the displayed stack for a single coffer can be zero.
                    if (item.ItemId != drop.ItemId || drop.Count!=1 || !drop.IsCoffer) continue;
                    // The visible rows may have compacted. Keep an already verified selection,
                    // even when another coffer with the same ItemId and Count is at row "slot".
                    if (window->SelectedItemIndex == i && agent->SelectedSlotIndex == slot)
                    {
                        index = i;
                        break;
                    }
                    if (index == -1 || i == slot) index = i;
                }
                RollDetails = $"物品行 {index}，已选行 {window->SelectedItemIndex}，目标槽 {slot}，已选槽 {agent->SelectedSlotIndex}";
                if (index < 0)
                {
                    RollDetails+=$" 首行 {window->Items[0].ItemId}/{window->Items[0].ItemCount}/{window->Items[0].Roll}";
                    return WindowStep.Wait;
                }
                if (window->SelectedItemIndex != index || agent->SelectedSlotIndex != slot)
                    return WindowStep.SelectItem;
                button = FindButton(window, vote);
                if (button == null) RollDetails += "，投点按钮不可用或不唯一";
                return button != null ? WindowStep.Click : WindowStep.Wait;
            }

            public bool Dispatch(WindowStep step, DutyDrop drop, DutyVote vote)
            {
                if (Resolve(drop, vote, out var window, out var notification, out var index, out var button) != step)
                    return false;
                switch (step)
                {
                    case WindowStep.OpenWindow:
                        var args = stackalloc BzGui.AtkValue[2];
                        args[0].SetInt(0);
                        args[1].SetInt(2);
                        notification->FireCallback(2, args, false);
                        return true;
                    case WindowStep.SelectItem:
                        var data = new BzGui.AtkEventData();
                        data.ListItemData.SelectedIndex = index;
                        window->ReceiveEvent(BzGui.AtkEventType.ListItemClick, 0, null, &data);
                        return true;
                    case WindowStep.Click:
                        window->AtkUnitBase.ClickComponent(button, (int)vote, BzGui.AtkEventType.ButtonClick);
                        return true;
                    default: return false;
                }
            }
        }
#endif
    }

    // Only the Crystarium representative's *already open* InclusionShop. No NPC interaction,
    // auto-close, generic Yes/No, or retries after a potentially accepted transaction.
    internal static class IdolShop
    {
        internal const uint Merchant = 1033780, Shop = 3801093, Zone = 819;
        internal enum Receipt { Pending, Confirmed, Conflict }

        internal readonly record struct Quote(ulong Owner, uint ItemId, int Price, int InitialIdols,
            int BagFree, ulong NpcObject, uint Addon, int Series, int Tab, int UiRow, int AgentRow,
            long ObservedAt);
        internal static int Cost(uint itemId) => itemId is < 30142 or > 30226 ? 0 :
            (itemId - 30142) % 5 is 1 or 3 ? 5 : 3;

        // CN ClassJob order and InclusionShopSeries, independent of tab visibility.
        internal static int Series(uint itemId) => itemId is < 30142 or > 30226 ? 0 :
            BozjaLoot.Jobs[(int)(itemId - 30142) / 5] switch
            {
                19 or 21 or 32 or 37 => 37, 22 => 38, 20 or 34 => 39, 30 => 41,
                23 or 31 or 38 => 40, 25 or 27 or 35 => 43, 24 or 28 or 33 => 42,
                _ => 0
            };

        internal readonly record struct DialogEvidence(uint Id, uint Parent, int SelectedRow, long CurrencyCount,
            long CurrencyId, string? ItemText, string? CurrencyText, string? BalanceText);

        // The CN client may show a root confirmation. A nonzero parent must be
        // the exact shop. The agent row is independent of the filtered UI index.
        internal static bool MeasuredDialog(in Quote q, string? expectedName, in DialogEvidence d) =>
            q.Addon != 0 && d.Id != 0 && d.Id != q.Addon && (d.Parent == 0 || d.Parent == q.Addon) &&
            q.AgentRow >= 0 && d.SelectedRow == q.AgentRow && d.CurrencyCount == 1 &&
            d.CurrencyId == BozjaLoot.Idol && q.Price > 0 && q.Price == Cost(q.ItemId) &&
            q.InitialIdols >= q.Price && expectedName is { Length: >= 4 } &&
            Label(d.ItemText, expectedName) && Label(d.CurrencyText, "大将军的雕像") &&
            d.BalanceText == q.InitialIdols.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // GetValueAsString can retain the two color payloads around a CN label.
        // Accept plain text too. Never accept a longer, different item containing it.
        private static bool Label(string? text, string expected)
        {
            if (text == null) return false;
            int start = text.IndexOf(expected, StringComparison.Ordinal);
            if (start < 0) return false;
            int end = start + expected.Length;
            if (start == 0) return end == text.Length;
            return end < text.Length && Colors(text.AsSpan(0,start)) && Colors(text.AsSpan(end));
            static bool Colors(ReadOnlySpan<char> s)
            {
                while (!s.IsEmpty)
                {
                    if (s.Length < 5 || s[0] != '\u0002' || s[1] is not ('H' or 'I')) return false;
                    int last = s.IndexOf('\u0003');
                    if (last < 4) return false;
                    s = s[(last+1)..];
                }
                return true;
            }
        }

        internal static Receipt Compare(Quote q, int idols, int acquired, out string why)
        {
            if (q.Price <= 0 || q.Price != Cost(q.ItemId) || q.InitialIdols < q.Price ||
                idols < 0 || acquired is < 0 or > 1 ||
                (idols != q.InitialIdols && idols != q.InitialIdols - q.Price))
            {
                why = "扣款或装备数量与本次兑换不符，已停止。请核对背包。";
                return Receipt.Conflict;
            }
            if (acquired == 1 && idols == q.InitialIdols - q.Price)
            {
                why = $"已消耗 {q.Price} 个大将军的雕像，装备已到账。";
                return Receipt.Confirmed;
            }
            why = acquired == 1 ? "装备已到账，正在核对雕像。" :
                idols < q.InitialIdols ? "已扣除雕像，正在等待装备到账。" : "正在等待兑换结果。";
            return Receipt.Pending;
        }

#if !BOZJA_CHECKS
        private static bool Reject(string reason, out string why) { why = reason; return false; }

        private static unsafe bool Visible(string name) =>
            BzAddon.TryGetByName(name, out BzGui.AtkUnitBase* window) && window != null && window->IsVisible;

        private static unsafe bool Context(uint item, bool allowDialog,
            out FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInclusionShop* agent,
            out FFXIVClientStructs.FFXIV.Client.UI.AddonInclusionShop* window,
            out ulong owner, out ulong npcObject, out string why)
        {
            agent = null; window = null; owner = npcObject = 0;
            if (Series(item) == 0) return Reject("仅支持本副本的 85 件理想化成品。", out why);
            if (!DalamudServices.Framework.IsInFrameworkUpdateThread || DalamudServices.IsUnloading)
                return Reject("兑换需要等待游戏线程。", out why);
            owner = DalamudServices.PlayerState.ContentId;
            if (!InventoryPort.Same(owner) || DalamudServices.ClientState.TerritoryType != Zone ||
                DalamudServices.DutyState.IsDutyStarted || DalamudServices.Condition[ConditionFlag.InCombat] ||
                DalamudServices.ObjectTable.LocalPlayer is not { IsDead: false, CurrentHp: > 0 })
                return Reject("请在水晶都的商店内兑换。", out why);
            var npc = TargetManager.Target;
            if (npc == null || !npc.IsValid() || npc.ObjectKind != ObjectKind.EventNpc ||
                npc.DataID != Merchant || npc.GameObjectID == 0)
                return Reject("请确认当前目标是水晶都的莫雯商会的商人。", out why);
            npcObject = npc.GameObjectID;
            if (Visible("SelectYesno") || Visible("ShopExchangeCurrencyDialog") ||
                Visible("ShopExchangeItem") || (!allowDialog && Visible("ShopExchangeItemDialog")))
                return Reject("请先处理已有的兑换或确认窗口。", out why);
            agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInclusionShop.Instance();
            window = DalamudServices.GameGUI.GetAddonByName<FFXIVClientStructs.FFXIV.Client.UI.AddonInclusionShop>("InclusionShop");
            if (window == null || !window->IsReady || !window->IsVisible || window->Id == 0 ||
                agent == null || !agent->IsAgentActive() || agent->GetAddonId() != window->Id ||
                agent->Data == null || agent->Data->InclusionShopId != Shop)
                return Reject("尚未打开指定商人的综合商店。", out why);
            var data = agent->Data;
            if (!data->IsShopReady || data->NeedsAddonRefresh || data->CategoryCount is 0 or > 30)
                return Reject("等待商店分类刷新。", out why);
            why = ""; return true;
        }

        private static unsafe int FindCategory(
            FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInclusionShop.AgentData* data, int series)
        {
            int found = -1;
            for (int i = 0; i < data->CategoryCount; ++i)
            {
                int ix = data->CategoryIndexMap[i];
                if (ix >= data->Categories.Length || data->Categories[ix].InclusionShopSeriesId != series) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        // Resolve the target subpage by its actual contents. Excel subrow 4 is not a UI tab.
        private static unsafe int FindTab(
            FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInclusionShop.AgentData* data, int category, uint item)
        {
            ref var cat = ref data->Categories[data->CategoryIndexMap[category]];
            if (cat.SubCategories == null || cat.SubCategoryCount is 0 or > 60 ||
                data->VisibleSubCategoryCount is < 2 or > 60) return -1;
            int found = -1;
            for (int tab = 1; tab < data->VisibleSubCategoryCount; ++tab)
            {
                int j = data->SubCategoryIndexMap[tab];
                if (j >= cat.SubCategoryCount) continue;
                ref var sub = ref cat.SubCategories[j];
                if (sub.ItemCount > sub.Items.Length) return -1;
                for (int k = 0; k < sub.ItemCount; ++k)
                {
                    if (sub.Items[k].GiveItemId[0] != item) continue;
                    if (found >= 0) return -1;
                    found = tab;
                }
            }
            return found;
        }

        // Caller must own the current interaction. One non-purchase action per call.
        // A true return with changed=true requires a fresh read on a later frame.
        internal static unsafe bool TryShowItem(uint itemId, out bool changed, out string why)
        {
            changed = false;
            if (!Context(itemId, false, out var agent, out _, out _, out _, out why)) return false;
            var data = agent->Data;
            int cat = FindCategory(data, Series(itemId));
            if (cat < 0) return Reject("未找到对应的职业分类。", out why);
            if (data->SelectedCategoryIndex != cat)
            {
                changed = true;
                agent->SelectCategory((byte)cat);
                why = "已请求切换职业分类，等待回读。"; return true;
            }
            int tab = FindTab(data, cat, itemId);
            if (tab < 0) return Reject("未找到唯一的理想化成品页，请确认商店解锁与筛选条件。", out why);
            if (data->SelectedSubCategoryTab == tab &&
                data->SelectedSubCategoryIndex == data->SubCategoryIndexMap[tab]) return true;
            if (!data->SelectSubCategory((byte)tab)) return Reject("成品页尚未就绪。", out why);
            changed = true;
            why = "已请求切换理想化成品页，等待回读。"; return true;
        }

        private static long Number(BzGui.AtkValue value) => value.Type switch
        {
            BzGui.AtkValueType.UInt => value.UInt,
            BzGui.AtkValueType.Int when value.Int >= 0 => value.Int,
            _ => -1
        };

        private static bool ReadCounts(ulong owner, out InventoryView counts, out string why)
        {
            counts = new InventoryView(owner);
            try
            {
                InventoryPort.Read(counts, countsOnly: true);
                why = ""; return true;
            }
            catch (InvalidOperationException ex) { return Reject(ex.Message, out why); }
        }

        internal static bool TryQuote(uint itemId, out Quote quote, out string why) =>
            ReadQuote(itemId, false, out quote, out why);

        private static unsafe bool ReadQuote(uint itemId, bool dialog, out Quote quote, out string why)
        {
            quote = default;
            if (!Context(itemId, dialog, out var agent, out var window, out var owner, out var npc, out why))
                return false;
            var data = agent->Data;
            int cat = FindCategory(data, Series(itemId));
            if (cat < 0 || data->SelectedCategoryIndex != cat)
                return Reject("当前职业分类不匹配。", out why);
            int tab = FindTab(data, cat, itemId);
            if (tab < 0 || data->SelectedSubCategoryTab != tab ||
                data->SelectedSubCategoryIndex != data->SubCategoryIndexMap[tab])
                return Reject("当前页面没有唯一匹配的理想化装备。", out why);
            ref var category = ref data->Categories[data->CategoryIndexMap[cat]];
            ref var sub = ref category.SubCategories[data->SelectedSubCategoryIndex];

            // Current typed AtkValues, cross-checked against the Agent. No Excel row is
            // ever sent to the UI. Order and number of filtered rows may be different.
            if (window->AtkValues == null || window->AtkValuesCount < 299)
                return Reject("商品列表尚未加载。", out why);
            var view = window->TypedAtkValues;
            long count = Number(view->ItemCount);
            if (count is < 1 or > 60 || count > sub.ItemCount || window->AtkValuesCount < 299 + count * 18)
                return Reject("商品数量待核实。", out why);
            int row = -1;
            for (int i = 0; i < count; ++i)
            {
                if (Number(view->Items[i].ItemId) != itemId) continue;
                if (row >= 0) return Reject("相同物品出现多次，已停止。", out why);
                row = i;
            }
            if (row < 0) return Reject("目标成品在当前筛选下不可见。", out why);
            int source = data->ItemIndexMap[row];
            if (source >= sub.ItemCount) return Reject("商品映射尚未就绪。", out why);
            ref var live = ref sub.Items[source];
            ref var shown = ref view->Items[row];
            int price = Cost(itemId);
            if (live.GiveItemId[0] != itemId || live.GiveAmount[0] != 1 || live.GiveItemHq[0] != 0 ||
                live.GiveItemId[1] != 0 || live.CostType[0] != 0 || live.CostItemId[0] != BozjaLoot.Idol ||
                live.CostAmount[0] != price || live.CostItemId[1] != 0 || live.CostItemId[2] != 0 ||
                live.CostAmount[1] != 0 || live.CostAmount[2] != 0 ||
                Number(shown.GiveCount) != 1 || Number(shown.GiveItemId[0]) != BozjaLoot.Idol ||
                Number(shown.GiveAmount[0]) != price || Number(shown.AmountOwned) != 0)
                return Reject("目标成品、数量、已有量或雕像单价与商店不一致。", out why);

            if (!ReadCounts(owner, out var bag, out why)) return false;
            if (bag.Live.GetValueOrDefault(itemId) != 0 || live.GiveItemOwnedCount[0] != 0)
                return Reject("背包、兵装库或身上已经有这件装备。", out why);
            if (bag.BagFree < 1) return Reject("请预留至少一个普通背包空位。", out why);
            int balance = bag.Bag.GetValueOrDefault(BozjaLoot.Idol);
            if (balance < price || live.CostOwnedCount[0] != balance)
                return Reject($"需 {price} 个雕像，背包有 {balance} 个，或商店余额尚未同步。", out why);
            var current = new Quote(owner, itemId, price, balance, bag.BagFree, npc, window->Id,
                Series(itemId), tab, row, source, InventoryPort.Now);
            if (dialog)
            {
                var dlg=DalamudServices.GameGUI.GetAddonByName<FFXIVClientStructs.FFXIV.Client.UI.AddonShopExchangeItemDialog>("ShopExchangeItemDialog");
                if(dlg==null || !dlg->IsVisible || !dlg->IsReady || dlg->AtkValuesCount<33 || dlg->AtkValues==null)
                    return Reject("兑换窗口未就绪。",out why);
                string Text(int j)=>dlg->AtkValues[j].GetValueAsString()??"";
                var measured = new DialogEvidence(dlg->Id,dlg->ParentId,data->SelectedItemIndex,
                    data->SelectedCurrencyCount,Number(shown.GiveItemId[0]),Text(6),Text(20),Text(32));
                var name=DalamudServices.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRow(itemId).Name.ExtractText();
                if(!MeasuredDialog(current,name,measured))
                    return Reject("兑换窗口的归属、商品、货币或余额不符。",out why);
            }
            quote = current;
            why = ""; return true;
        }

        internal static Receipt CheckReceipt(Quote quote, out string why)
        {
            if (!InventoryPort.Same(quote.Owner) || DalamudServices.ClientState.TerritoryType != Zone)
            {
                why = "角色或场景已变化。请人工核对兑换结果。"; return Receipt.Conflict;
            }
            if (!ReadCounts(quote.Owner, out var bag, out why)) return Receipt.Pending;
            return Compare(quote, bag.Bag.GetValueOrDefault(BozjaLoot.Idol),
                bag.Live.GetValueOrDefault(quote.ItemId), out why);
        }

        // Host creates one order after an up-to-date, explicit missing-item decision
        // for this owner. authorized must remain true through confirmation. Retain
        // this instance until terminal, including after cancellation or a shutdown.
        internal sealed class Order(Quote quote)
        {
            private enum Phase { New, Dialog, Sent, Finished }
            private Phase phase;
            internal Func<uint,bool,string?>? BeforeDispatch { private get; set; }
            // Set immediately before the first native callback. An earlier
            // cancellation can still close our shop without leaving a dialog.
            internal bool Selected { get; private set; }
            // Preserve this across Phase.Finished. A late or partial receipt
            // must never be reclassified as an unsubmitted, cancelled choice.
            internal bool MightHaveCharged { get; private set; }
            private Receipt? CheckInventory(bool confirm,out string why)
            {
                string? issue=BeforeDispatch==null ? "缺少 Omni 库存核对，已停止兑换" :
                    BeforeDispatch(quote.ItemId,confirm);
                if(issue==null){why="正在核对 Omni 库存";return Receipt.Pending;}
                if(issue.Length>0)return Finish(Receipt.Conflict,issue,out why);
                why="";
                return null;
            }
            private long sentAt;
            private Receipt terminal;
            private string message = "";

            private Receipt Finish(Receipt state, string text, out string why)
            {
                terminal = state; phase = Phase.Finished;
                why = message = text; return state;
            }

            internal Receipt Tick(bool authorized, out string why)
            {
                if (phase == Phase.Finished) { why = message; return terminal; }
                try { return Step(authorized, out why); }
                catch (Exception ex)
                {
                    return Finish(Receipt.Conflict, $"兑换状态未知（{ex.GetType().Name}），请核对背包，未重发。", out why);
                }
            }

            internal bool Submitted => phase == Phase.Sent;
            private static unsafe void Choose(Quote q)
            {
                var window = DalamudServices.GameGUI.GetAddonByName<FFXIVClientStructs.FFXIV.Client.UI.AddonInclusionShop>("InclusionShop");
                if (window == null || !window->IsReady || !window->IsVisible || window->Id != q.Addon)
                    throw new InvalidOperationException("商店窗口已变化");
                BzGui.AtkValue* args = stackalloc BzGui.AtkValue[3];
                args[0] = new() { Type = BzGui.AtkValueType.Int, Int = 14 };
                args[1] = new() { Type = BzGui.AtkValueType.UInt, UInt = (uint)q.UiRow };
                args[2] = new() { Type = BzGui.AtkValueType.UInt, UInt = 1 };
                window->FireCallback(3, args);
            }

            private unsafe Receipt Step(bool authorized, out string why)
            {
                long now = InventoryPort.Now;
                if (phase == Phase.New)
                {
                    if (!authorized || now < quote.ObservedAt || now - quote.ObservedAt > 5_000)
                        return Finish(Receipt.Conflict, "已取消或报价过期，未选择商品。", out why);
                    if (CheckInventory(false,out why) is { } selection)return selection;
                    if (!TryQuote(quote.ItemId, out var fresh, out var reason))
                        return Finish(Receipt.Conflict, reason, out why);
                    if ((fresh with { ObservedAt = quote.ObservedAt }) != quote)
                        return Finish(Receipt.Conflict, "商店、背包或角色已变化，未选择商品。", out why);
                    phase = Phase.Dialog; sentAt = now; Selected = true;
                    Choose(quote);
                    why = "已选择一件成品，等待核对兑换窗口。";
                    return Receipt.Pending;
                }

                if (!InventoryPort.Same(quote.Owner) || DalamudServices.ClientState.TerritoryType != Zone)
                    return Finish(Receipt.Conflict, "角色或场景已变化，请核对本次结果。", out why);
                if (ReadCounts(quote.Owner, out var bag, out var info))
                {
                    int idols = bag.Bag.GetValueOrDefault(BozjaLoot.Idol);
                    int piece = bag.Live.GetValueOrDefault(quote.ItemId);
                    MightHaveCharged |= piece != 0 || idols != quote.InitialIdols;
                    var actual = Compare(quote, idols, piece, out info);
                    if (actual != Receipt.Pending) return Finish(actual, info, out why);
                    // Any partial delivery permanently disables confirmation. Another
                    // module or the user may already have accepted the native dialog.
                    if (phase == Phase.Dialog && (piece != 0 || idols != quote.InitialIdols))
                    {
                        phase = Phase.Sent; sentAt = now;
                    }
                }
                else
                {
                    if (now - sentAt > 12_000)
                        return Finish(Receipt.Conflict, "背包未就绪，请核对本次结果，未重发。", out why);
                    if (!authorized && phase == Phase.Dialog)
                        return Finish(Receipt.Conflict, "已停止，请自行核对未决窗口。", out why);
                    why = info; return Receipt.Pending;
                }
                if (phase == Phase.Sent)
                {
                    if (now - sentAt > 12_000)
                        return Finish(Receipt.Conflict, "兑换回执不完整，请核对背包，未重发。", out why);
                    why = info; return Receipt.Pending;
                }
                if (!authorized || now - sentAt > 5_000)
                    return Finish(Receipt.Conflict, "已取消或等待超时，未确认兑换。请自行核对窗口。", out why);
                var popup = DalamudServices.GameGUI.GetAddonByName<FFXIVClientStructs.FFXIV.Client.UI.AddonShopExchangeItemDialog>("ShopExchangeItemDialog");
                if (popup == null || !popup->IsVisible || !popup->IsReady || now - sentAt < 150)
                {
                    why = "等待专属兑换确认窗口。"; return Receipt.Pending;
                }
                if (CheckInventory(true,out why) is { } confirmation)return confirmation;
                // Never retain a popup pointer across a host-side check.
                popup = DalamudServices.GameGUI.GetAddonByName<FFXIVClientStructs.FFXIV.Client.UI.AddonShopExchangeItemDialog>("ShopExchangeItemDialog");
                if (popup == null || !popup->IsVisible || !popup->IsReady ||
                    popup->Id == 0 || (popup->ParentId != 0 && popup->ParentId != quote.Addon) ||
                    popup->ExchangeButton == null || !popup->ExchangeButton->IsEnabled)
                    return Finish(Receipt.Conflict, "确认窗口归属或按钮状态不明，未确认兑换。", out why);
                if (!ReadQuote(quote.ItemId, true, out var seen, out var detail))
                    return Finish(Receipt.Conflict, detail, out why);
                if ((seen with { ObservedAt = quote.ObservedAt }) != quote)
                    return Finish(Receipt.Conflict, "商店、背包或角色已变化，未确认兑换。", out why);
                phase = Phase.Sent; sentAt = now;
                MightHaveCharged = true;
                BzGui.AtkValue confirm = new() { Type = BzGui.AtkValueType.Int, Int = 0 };
                popup->FireCallback(1, &confirm, true);
                why = "已发送一次兑换确认，等待雕像扣款及成品入包。"; return Receipt.Pending;
            }
        }
#endif
    }

    // One instance per completed duty and local character. A command is not a receipt.
    internal sealed class VictoryStand(ulong actor, long round, long sequence)
    {
        internal enum Result { Proceed, Wait, Send, Stop }
        internal readonly record struct Sample(ulong Actor, long Round, long Sequence,
            bool Authorized, bool SameDuty, bool Completed, bool InCombat, bool Valid,
            bool Dead, uint Hp, bool ExactNotice);
        internal static bool Matches(bool ready, uint componentId, bool isBase, uint labelId,
            bool isText, bool visibleEnabled, string? label, bool blocked) =>
            ready && !blocked && componentId == 2 && isBase && labelId == 2 && isText &&
            visibleEnabled && string.Equals(label, "返回回归点", StringComparison.Ordinal);

        private bool stopped, sent, recovered, permit;
        private long until, steady = -1;
        internal bool Sent => sent;
        internal void Stop() => stopped = true;
        private bool Same(Sample s) => !stopped && actor != 0 && round > 0 && sequence > 0 &&
            s.Actor == actor && s.Round == round && s.Sequence == sequence && s.Authorized && s.SameDuty;
        private static bool Eligible(Sample s) => s.Completed && !s.InCombat && s.Valid &&
            s.Dead && s.Hp == 0 && s.ExactNotice;
        internal bool TakePermit(Sample fresh, long now)
        {
            if (!permit) return false;
            permit = false;
            return sent && !recovered && now < until && Same(fresh) && Eligible(fresh);
        }

        internal Result Tick(Sample s, long now)
        {
            if (!Same(s) || (until != 0 && now >= until))
            { Stop(); return Result.Stop; }
            if (s.Valid && !s.Dead && s.Hp > 0 && s.Completed && !s.InCombat)
            {
                if (until == 0) return Result.Proceed;
                if (steady < 0) steady = now;
                if (now - steady < 150) return Result.Wait;
                until = 0;
                recovered = true;
                return Result.Proceed;
            }
            steady = -1;
            if (recovered && s.Valid && s.Dead) { Stop(); return Result.Stop; }
            if (until == 0) until = now + 15_000;
            if (sent || recovered || !Eligible(s)) return Result.Wait;
            // Consume the attempt before executing any native operation, even if it throws.
            sent = permit = true;
            until = now + 20_000;
            return Result.Send;
        }
    }

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    private sealed partial class Session
    {
        private VictoryStand? stand;
        private DutyPort? standDuty;
        private ulong standAsked;

        private bool CanObserveSettleLife()
        {
            var p = DalamudServices.ObjectTable.LocalPlayer;
            if (p == null || !p.IsValid() || p.MaxHp == 0) return false;
            if (!p.IsDead && p.CurrentHp > 0) return true;
            return p.IsDead && p.CurrentHp == 0 && standAsked != actor &&
                !DService.Instance().DutyState.IsDutyStarted;
        }
        private static readonly string[] StandDialogs =
            { "SelectYesno", "SelectString", "SelectIconString", "Talk", "Request", "Revive", "Raise" };

        private static unsafe bool ExactReturnNotice()
        {
            if (!BzAddon.TryGetByName("_NotificationRevive", out BzGui.AtkUnitBase* view) ||
                view == null || !view->IsReady || !view->IsVisible || view->RootNode == null ||
                !view->RootNode->IsVisible() || view->NumBlockingAddons != 0) return false;
            foreach (var name in StandDialogs)
                if (BzAddon.TryGetByName(name, out BzGui.AtkUnitBase* dialog) &&
                    dialog != null && dialog->IsVisible) return false;
            var node = view->GetComponentNodeById(2);
            if (node == null || node->Component == null || node->Component->OwnerNode != node ||
                node->Component->GetComponentType() != BzGui.ComponentType.Base) return false;
            var text = node->Component->GetTextNodeById(2);
            return text != null && VictoryStand.Matches(view->IsReady && view->IsVisible,
                node->AtkResNode.NodeId, true, text->AtkResNode.NodeId,
                text->AtkResNode.Type == BzGui.NodeType.Text,
                node->AtkResNode.IsVisible() && text->AtkResNode.IsVisible() &&
                (node->AtkResNode.NodeFlags & BzGui.NodeFlags.Enabled) != 0 &&
                (text->AtkResNode.NodeFlags & BzGui.NodeFlags.Enabled) != 0,
                text->NodeText.ToString(), view->NumBlockingAddons != 0);
        }

        private VictoryStand.Sample StandSample(bool inspect)
        {
            var active = !cancelled && armed && confirmedEnd && step is (Stage.Won or Stage.Loot) &&
                team != null && duty is { Stopped: false } && ReferenceEquals(duty, standDuty) &&
                InventoryPort.Same(actor) && jobAtStart != 0 && InventoryPort.Job == jobAtStart;
            var here = DalamudServices.ClientState.TerritoryType == Territory &&
                GameState.ContentFinderCondition == DutyPort.FinderId;
            var completed = here && GameState.IsDutyCompleted && !DService.Instance().DutyState.IsDutyStarted;
            var busy = Game.Combat || combat.Running || Round.Active;
            var p = DalamudServices.ObjectTable.LocalPlayer;
            var valid = p != null && p.IsValid() && p.MaxHp > 0 && (!p.IsDead || !p.IsCasting);
            var dead = valid && p!.IsDead;
            var hp = valid ? p!.CurrentHp : 0u;
            var exact = false;
            if (inspect && active && completed && !busy && dead && hp == 0)
            {
                var party = Game.Party();
                exact = party.HasLeader && party.Zone == Territory && party.Self == actor &&
                    bound.SameParty(party) && bound.Leader == party.Leader && ExactReturnNotice();
            }
            return new(actor, me.Round, me.Sequence, active, here, completed, busy, valid, dead, hp, exact);
        }

        private bool TryStandAfterWin(long now)
        {
            try
            {
                if (!ReferenceEquals(standDuty, duty)) { standDuty = duty; stand = null; }
                // Ordinary living players keep their original path, including manual loot interaction.
                if (stand == null && DalamudServices.ObjectTable.LocalPlayer is { } player &&
                    player.IsValid() && !player.IsDead && player.CurrentHp > 0) return true;
                var gate = stand ??= new(actor, me.Round, me.Sequence);
                var result = gate.Tick(StandSample(!gate.Sent), now);
                if (result == VictoryStand.Result.Proceed) return true;
                boxes.Withdraw(ref me);
                lastReady = noPeerSince = 0;
                if (result == VictoryStand.Result.Stop)
                { Halt("通关后复活条件变化或等待超时，已停止分配"); return false; }
                if (result == VictoryStand.Result.Send)
                {
                    if (!gate.TakePermit(StandSample(true), Now) || cancelled)
                    { gate.Stop(); Halt("回归前角色、副本或提示已变化，已取消"); return false; }
                    if (standAsked == actor)
                    { gate.Stop(); Halt("本次通关已请求过返回回归点，不重复发送"); return false; }
                    standAsked = actor;
                    OmenTools.Interop.Game.ExecuteCommand.Implementations.ReviveCommand.ReturnToHomePoint();
                    Log("通关后本人倒地，已请求返回回归点，等待生命值恢复", true);
                }
                Message = gate.Sent ? "已请求返回回归点，等待本人恢复" : "通关后等待本人恢复或出现返回回归点提示";
                return false;
            }
            catch (Exception ex)
            {
                stand?.Stop();
                boxes.Withdraw(ref me);
                lastReady = 0;
                Halt("通关后复活检查失败，停止分配 · " + ex.GetType().Name);
                return false;
            }
        }
    }
#endif

    internal static class IdolFare
    {
        internal const uint Inn = 179, Gridania = 132, Crystarium = 819;
        internal const uint Agent = 1000102, Seller = 1033780;
        internal readonly record struct Purse(uint Gil, int Tickets);
        internal readonly record struct Quote(uint Zone, uint Point, uint Destination, uint Price,
            bool FreeSlot, bool FreeMark, int Matches, bool Normal, bool Unlocked, bool Refreshed,
            uint? Mode, uint? Threshold, Purse Bag);

        internal static bool Permit(Quote q, bool back, uint limit, out string why)
        {
            if (q.Zone != (back ? Crystarium : Inn) || q.Point != (back ? 2u : 133u) ||
                q.Destination != (back ? Gridania : Crystarium) || !q.Normal ||
                q.Matches != 1 || !q.Unlocked || !q.Refreshed || q.Bag.Tickets < 0)
            { why = "传送起点、目的地、解锁状态或实时费用无法确认"; return false; }
            if (q.FreeSlot != q.FreeMark || q.FreeMark != (q.Price == 0))
            { why = "传送报价与免费槽标记不一致"; return false; }
            if (q.Price > limit || q.Price > q.Bag.Gil)
            { why = $"本程需 {q.Price} 金币，上限 {limit}，持有 {q.Bag.Gil}，未发起传送"; return false; }
            if (q.Price > 0 && q.Bag.Tickets > 0 && q.Mode != 2 &&
                !(q.Mode is 3 or 4 && q.Threshold is uint floor && q.Price < floor))
            { why = "当前传送设置可能弹出确认或消耗传送网使用券，未发起传送"; return false; }
            why = $"本程报价 {q.Price} 金币，持券 {q.Bag.Tickets} 张";
            return true;
        }
        internal static bool Settled(Quote q, uint zone, Purse after) =>
            zone == q.Destination && q.Bag.Gil >= q.Price &&
            after.Gil == q.Bag.Gil - q.Price && after.Tickets == q.Bag.Tickets;
        // A slow mesh load must not consume a separate, shorter approach window.
        // After the first approach only a visible, verified seller can advance the trip.
        internal static bool CanApproach(bool staged, long now, long waitUntil) =>
            !staged && now < waitUntil;
        // A cleared vnav path and a stationary player are distinct observations.
        // Never call the single-use arrival grant on a frame that just stopped the path.
        internal sealed class SellerArrival
        {
            internal enum Result { Waiting, Ready, Stopped }
            private ulong seller;
            private long first, last, stillSince = -1;
            private bool finished;
            internal bool Pending => seller != 0 && !finished;
            internal Result Observe(ulong id, long now, bool moving)
            {
                if (finished || id == 0 || now < last ||
                    seller != 0 && (id != seller || now - first >= 3000))
                { finished = true; return Result.Stopped; }
                if (seller == 0) { seller = id; first = now; }
                last = now;
                if (moving) stillSince = -1;
                else if (stillSince < 0) stillSince = now;
                else if (now - stillSince >= 150) { finished = true; return Result.Ready; }
                return Result.Waiting;
            }
        }
        internal static bool AllowedZone(uint start, uint current, bool back, bool requested) =>
            current == start || requested && current == (back ? Gridania : Crystarium);
    }

#if !BOZJA_HOST_TEST
    // Owner and host come from the current validated InventoryView, never a prior login.
    // sameSession covers the local login epoch. authorized controls new activation only.
#if BOZJA_CHECKS
    internal static class RepairPublic
#else
    internal sealed class RepairPublic(ulong owner, string host, Func<bool> sameSession, Func<bool> authorized)
#endif
    {
        private const string Name = "AutoRepair";
#if !BOZJA_CHECKS
        internal RepairLease Create() => new(sameSession, Read, SetTemporary, authorized);
#endif

        private static void Require(bool valid)
        {
            if (!valid) throw new InvalidOperationException("Omni 自动修理回执不一致。");
        }
        private static JsonElement Response(string text)
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            Require(root.ValueKind == JsonValueKind.Object && root.GetProperty("schemaVersion").GetInt32() == 1 &&
                root.GetProperty("available").GetBoolean() &&
                (!root.TryGetProperty("error", out var err) || err.ValueKind == JsonValueKind.Null));
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in root.EnumerateObject()) Require(names.Add(p.Name));
            return root.Clone();
        }

        private static (bool Enabled, bool Saved, bool Can) Module(JsonElement module)
        {
            Require(module.GetProperty("module").GetString() == Name);
            bool enabled = module.GetProperty("enabled").GetBoolean();
            bool saved = module.GetProperty("configuredEnabled").GetBoolean();
            Require(module.GetProperty("temporary").GetBoolean() == (enabled != saved));
            return (enabled, saved, module.GetProperty("canEnable").GetBoolean());
        }

        internal static RepairLease.Status Verify(ulong actor, string instance,
            string accessText, string moduleText, string repairText)
        {
            var access = Response(accessText);
            Require(actor != 0 && !string.IsNullOrWhiteSpace(instance) &&
                access.GetProperty("canExecute").GetBoolean() &&
                access.GetProperty("instanceID").GetString() == instance &&
                access.GetProperty("characterContentID").GetString() ==
                    actor.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var state = Module(Response(moduleText));
            var repair = Response(repairText);
            bool busy = repair.GetProperty("busy").GetBoolean();
            bool executable = repair.GetProperty("canExecute").GetBoolean();
            if (repair.TryGetProperty("operation", out var op) && op.ValueKind != JsonValueKind.Null)
            {
                Require(op.ValueKind == JsonValueKind.Object);
                var opState = op.GetProperty("state").GetString();
                Require(opState is "Running" or "Succeeded" or "Failed" or "Cancelled" or "Unconfirmed");
                if (opState == "Running") Require(busy);
            }
            // canExecute can fall while we are the only temporary owner.
            // A valid negative is still useful for safe release.
            return new(state.Enabled, state.Saved, busy, state.Can, executable);
        }

        internal static bool VerifyChange(string text, bool expected)
        {
            var root = Response(text);
            var state = Module(root);
            return root.GetProperty("accepted").GetBoolean() && !state.Saved && state.Enabled == expected;
        }

#if !BOZJA_CHECKS
        internal Task<RepairLease.Status> Read()
        {
            Require(sameSession() && InventoryPort.Same(owner) && !string.IsNullOrWhiteSpace(host));
            var api = DalamudServices.PluginInterface;
            var access = api.GetIpcSubscriber<Task<string>>("OmniToolbox.Access.GetStatus");
            var module = api.GetIpcSubscriber<string,Task<string>>("OmniToolbox.Module.GetStatus");
            var repair = api.GetIpcSubscriber<Task<string>>("OmniToolbox.AutoRepair.GetStatus");
            Require(access.HasFunction && module.HasFunction && repair.HasFunction);
            return Parse(access.InvokeFunc(), module.InvokeFunc(Name), repair.InvokeFunc());
        }

        private async Task<RepairLease.Status> Parse(Task<string> access, Task<string> module, Task<string> repair)
        {
            var raw = await Task.WhenAll(access, module, repair).ConfigureAwait(false);
            return Verify(owner, host, raw[0], raw[1], raw[2]);
        }

        // The lease invokes this only after a verified read with saved=false and busy=false.
        // IPC/模块.md specifies (moduleName,enabled,affectConfig). Never persist this request.
        private Task<bool> SetTemporary(bool enabled)
        {
            // The fresh DR lookup in authorized can run foreign code. Check the actor
            // and login again at the actual dispatch edge for both directions.
            Require(sameSession() && InventoryPort.Same(owner));
            var api = DalamudServices.PluginInterface;
            var gate = api.GetIpcSubscriber<string,bool,bool,Task<string>>("OmniToolbox.Module.SetEnabled");
            Require(gate.HasFunction);
            return ParseChange(gate.InvokeFunc(Name, enabled, false), enabled);
        }
        private static async Task<bool> ParseChange(Task<string> task, bool expected) =>
            VerifyChange(await task.ConfigureAwait(false), expected);
#endif
    }
#endif

    // One character, login, provider and run. Framework-thread tick only.
    // read = validated Module.GetStatus plus AutoRepair.GetStatus for this instance.
    // setTemporary = one explicit temporary SetEnabled request. True requires an
    // affirmative response for the exact module. Never pass a command acceptance.
    internal sealed class RepairLease(
        Func<bool> sameSession,
        Func<Task<RepairLease.Status>> read,
        Func<bool,Task<bool>> setTemporary,
        Func<bool>? mayStart = null)
    {
        internal readonly record struct Status(bool Enabled, bool Configured, bool Busy, bool MayEnable, bool CanExecute = true);
        internal enum Result { Waiting, Ready, Restored, Blocked, Uncertain, Deferred }
        private enum Phase { Initial, TurningOn, VerifyOn, Held, TurningOff, VerifyOff, Done }
        private const long Limit = 10_000;

        private Phase phase;
        private Task<Status>? probe;
        private Task<bool>? change;
        private bool stopping, owned, inTick, ackUnknown;
        private long probeAt;
        private long next, due, stopBy, busySince = -1;
        private bool seenEnabled, externalChange;
        private int failures;
        private Result terminal;
        private string message = "";

        internal bool Pending => phase != Phase.Done;
        // No gameplay lock after the deadline. Retain only this lease for a
        // late receipt, fresh same-owner readback and, if owed, a single return.
        internal bool Deferred { get; private set; }
        internal bool CanRecheck => Deferred && change is { IsCompleted:false } && probe == null && next == long.MaxValue;
        internal void Recheck()
        {
            if (!CanRecheck) return;
            failures = 0;
            next = 0;
        }
        internal bool OwnsTemporaryEnable => owned;
        internal bool StopRequested => stopping;
        internal bool MayHaveChanged => owned || phase is Phase.TurningOn or Phase.VerifyOn or Phase.TurningOff or Phase.VerifyOff;

        private static void Observe(Task? task)
        {
            if (task == null) return;
            if (task.IsCompleted) { _ = task.Exception; return; }
            // No continuation captures a Session, provider or game object.
            _ = task.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        internal void InvalidateSnapshot()
        {
            Observe(probe);
            probe = null;
            next = 0;
        }

        internal Result Abandon(out string why)
        {
            if (!Pending) { why = message; return terminal; }
            return End(MayHaveChanged ? Result.Uncertain : Result.Blocked,
                MayHaveChanged ? "角色、登录或 Omni 实例已变化，请核对原角色的自动修理开关。"
                               : "角色或登录已变化，未改动自动修理开关。", out why);
        }
        internal void RequestStop()
        {
            if (stopping) return;
            stopping = true;
            // Even a pending VerifyOn read can predate a manual change.
            InvalidateSnapshot();
        }

        private Result End(Result result, string text, out string why)
        {
            InvalidateSnapshot();
            Observe(change);
            change = null;
            phase = Phase.Done;
            why = message = text;
            terminal = result;
            return result;
        }

        private Result Change(bool enabled, long now, out string why)
        {
            if (enabled && mayStart?.Invoke() == false)
                return End(Result.Blocked, "启动条件已变化，未启用 Omni 自动修理。", out why);
            // Change state before dispatch, including when dispatch throws.
            phase = enabled ? Phase.TurningOn : Phase.TurningOff;
            due = now + Limit;
            ackUnknown = false;
            seenEnabled = externalChange = false;
            try { change = setTemporary(enabled) ?? throw new InvalidOperationException(); }
            catch (Exception ex) { change = Task.FromException<bool>(ex); }
            why = enabled ? "正在临时启用自动修理。" : "正在归还自动修理开关。";
            return Result.Waiting;
        }

        internal Result Tick(bool wanted, long now, out string why)
        {
            if (!wanted) RequestStop();
            if (phase == Phase.Done) { why = message; return terminal; }
            if (inTick) { why = "正在核实自动修理。"; return Result.Waiting; }
            inTick = true;
            try
            {
                if (stopping && stopBy == 0) stopBy = now + Limit;
                if (stopping && now >= stopBy) Deferred = true;
                var result = Advance(now, out why);
                if (!Deferred || result != Result.Waiting) return result;
                if (why == "正在核对自动修理状态。")
                    why = message;
                if (why.Length == 0)
                    why = "自动修理归还超时，正在单独核对开关。";
                message = why;
                return Result.Deferred;
            }
            catch (Exception ex)
            {
                bool untouched = phase == Phase.Initial;
                return End(untouched ? Result.Blocked : Result.Uncertain,
                    $"自动修理状态异常（{ex.GetType().Name}），请核对开关，未重发。", out why);
            }
            finally { inTick = false; }
        }

        private Result Advance(long now, out string why)
        {
            if (stopping && (phase == Phase.Initial || (phase == Phase.Held && !owned)))
                return End(Result.Restored, "未改动自动修理开关。", out why);

            if (!sameSession()) return Abandon(out why);
            if (change is { IsCompleted:false })
            {
                if (now < due)
                {
                    why = stopping ? "等待自动修理开关请求收尾，不重发。" : "等待自动修理开关回执。";
                    return Result.Waiting;
                }
                RequestStop();
                Deferred = true;
                // Observe independently. A switch seen on is not proof this
                // request enabled it. Only the original receipt may confer ownership.
            }
            else if (change != null)
            {
                var ack = change;
                change = null;
                InvalidateSnapshot();
                failures = 0;
                if (!ack.IsCompletedSuccessfully || !ack.Result)
                {
                    _ = ack.Exception;
                    ackUnknown = true;
                    RequestStop();
                }
                phase = phase == Phase.TurningOn ? Phase.VerifyOn : Phase.VerifyOff;
                if (externalChange)
                    return End(Result.Uncertain, "等待回执时自动修理设置已变化，保留玩家选择。", out why);
                due = now + Limit;
            }
            // Never use a read that slept across a long frame or zoning.
            if (probe is { IsCompleted: true } && now - probeAt > 1500)
            {
                InvalidateSnapshot();
                return ReadFailed(now, out why);
            }

            why = change != null ? (message.Length > 0 ? message : "自动修理开关请求超时，正在单独核对，未重发。")
                                 : "正在核对自动修理状态。";
            if (now < next)
            {
                if (phase != Phase.Held || stopping || busy) return Result.Waiting;
                why = owned ? "自动修理已临时开启。" : "保留已开启的自动修理。";
                return Result.Ready;
            }
            if (probe == null)
            {
                probeAt = now;
                try { probe = read() ?? throw new InvalidOperationException(); }
                catch (Exception ex) { probe = Task.FromException<Status>(ex); }
                readDue = now + 8000;
            }
            if (!probe.IsCompleted)
            {
                if (now >= readDue)
                {
                    InvalidateSnapshot();
                    return ReadFailed(now, out why);
                }
                return Result.Waiting;
            }
            var completed = probe;
            probe = null;
            if (!completed.IsCompletedSuccessfully)
            {
                _ = completed.Exception;
                return ReadFailed(now, out why);
            }
            failures = 0;
            var state = completed.Result;
            if (!sameSession()) return Abandon(out why);
            if (change != null)
            {
                // Check once on timeout, then only on invalidation (zone, new
                // attempt) or completion. Never spin on a lost IPC response.
                next = long.MaxValue;
                externalChange |= state.Configured || seenEnabled && !state.Enabled;
                seenEnabled |= state.Enabled;
                string observed = state.Enabled ? "开启" : "关闭";
                string requested = phase == Phase.TurningOn ? "启用" : "关闭";
                why = $"Omni 自动修理{requested}回执超时，当前{observed}。未重发，可继续刷取，请核对开关。";
                return Result.Waiting;
            }
            busy = state.Busy;
            if (!busy) busySince = -1;
            else if (busySince < 0) busySince = now;
            if (phase == Phase.Initial)
            {
                if (stopping) return End(Result.Restored, "未改动自动修理开关。", out why);
                if (state.Enabled)
                {
                    phase = Phase.Held;
                    owned = false; // Already enabled by the player or another task.
                }
                else
                {
                    if (state.Configured || !state.MayEnable)
                        return End(Result.Blocked, "自动修理配置或权限未核实，未改动开关。", out why);
                    if (busy) return WaitForIdle(now, out why);
                    return Change(true, now, out why);
                }
            }

            if (phase == Phase.VerifyOn || phase == Phase.VerifyOff)
            {
                if (phase == Phase.VerifyOn && ackUnknown)
                    return End(Result.Uncertain, state.Enabled
                        ? "自动修理已开启但发起者未确认，保留原状，请检查。"
                        : "自动修理启用请求未确认，当前关闭，未重发。", out why);
                if (state.Configured)
                    return End(Result.Uncertain, "自动修理持久设置已变化，未覆盖。", out why);
                if (phase == Phase.VerifyOn && seenEnabled && !state.Enabled)
                    return End(Result.Restored, "回执到达时自动修理已由外部关闭，不再接管。", out why);
                if (state.Enabled != (phase == Phase.VerifyOn))
                {
                    if (now >= due) return End(Result.Uncertain, "未确认自动修理开关变更，未重发。", out why);
                    next = now + 250;
                    return Result.Waiting;
                }
                if (phase == Phase.VerifyOff)
                {
                    owned = false;
                    return End(Result.Restored, "自动修理已恢复原来的关闭状态。", out why);
                }
                phase = Phase.Held;
                owned = true;
            }
            if (!state.Enabled)
            {
                owned = false;
                return End(stopping && !state.Configured ? Result.Restored : Result.Blocked,
                    "自动修理已由外部关闭，不重新开启。", out why);
            }
            if (owned && state.Configured)
            {
                owned = false;
                return End(Result.Uncertain, "自动修理已被设为常开，保留外部设置。", out why);
            }
            if (busy) return WaitForIdle(now, out why);
            if (!state.CanExecute)
            {
                if (!owned) return End(Result.Blocked, "自动修理暂不可用，保留外部开关。", out why);
                RequestStop();
            }
            if (stopping)
            {
                if (!owned) return End(Result.Restored, "保留原来开启的自动修理。", out why);
                return Change(false, now, out why);
            }
            next = now + 5000;
            why = owned ? "自动修理已临时开启。" : "保留已开启的自动修理。";
            return Result.Ready;
        }
        private Result WaitForIdle(long now, out string why)
        {
            if (now - busySince >= Limit)
            {
                if (!owned) return End(Result.Blocked, "Omni 自动修理持续忙碌，未改动原开关。", out why);
                RequestStop();
                Deferred = true;
            }
            next = now + (Deferred ? 5000 : 250);
            why = Deferred ? "Omni 自动修理持续忙碌，可继续刷取。空闲后将核对并归还本次临时开关。"
                           : "等待正在进行的修理结束。";
            return Result.Waiting;
        }

        private Result ReadFailed(long now, out string why)
        {
            ++failures;
            busy = true;
            if (change != null && failures >= 3)
            {
                next = long.MaxValue;
                why = "Omni 自动修理开关回执超时，状态未读到。未重发，可继续刷取，请核对开关。";
                return Result.Waiting;
            }
            if (failures >= 3 && !MayHaveChanged)
                return End(Result.Blocked, "自动修理状态未核实，未改动开关。", out why);
            if (failures >= 3) RequestStop();
            if (failures >= 8)
                return End(Result.Uncertain, "自动修理回读失败，请核对开关，未重复切换。", out why);
            next = now + (failures >= 3 ? 1000 : 500);
            why = stopping ? "正在重新核实自动修理开关，未重复切换。" : "正在核对自动修理状态。";
            return Result.Waiting;
        }

        private bool busy;
        private long readDue;
    }

    // Combat jobs only. Role actions do not depend on catching or dealing damage.
    internal static uint ShockAction(uint job) => job switch
    {
        19 or 21 or 32 or 37 => 7548,                  // tank
        20 or 22 or 30 or 34 or 39 or 41 => 7548,     // melee
        23 or 31 or 38 => 7548,                       // physical ranged
        24 or 28 or 33 or 40 => 7559,                 // healer
        25 or 27 or 35 or 42 => 7559,                 // magical ranged
        _ => 0
    };
    internal static uint ShockStatus(uint action) => action switch {7548=>1209,7559=>160,_=>0};

    // Read a weaponskill's recast only. Bootshine is not an opener or a dispatch.
    internal static uint ShockGcd(uint job) => ShockAction(job)!=7548 ? 0u : job==20 ? 53u : PullAction(job);

    internal static (uint Status,uint Action,string Name) OpeningStance(Role role,uint job) =>
        role!=Role.Catch ? (0u,0u,"") : job switch
        {
            19 => (79u,28u,"钢铁信念"),
            21 => (91u,48u,"守护"),
            32 => (743u,3629u,"深恶痛绝"),
            37 => (1833u,16142u,"王室亲卫"),
            _ => (0u,0u,"")
        };

    internal static uint PullAction(uint job) => job switch
    {
        19 => 24, 21 => 46, 22 => 90, 23 => 97, 24 => 119, 25 => 141,
        27 => 163, 28 => 17869, 30 => 2247, 31 => 2866, 32 => 3624,
        33 => 3596, 34 => 7486, 35 => 7503, 37 => 16143, 38 => 15989,
        39 => 24386, 40 => 24283, 41 => 34632, 42 => 34650, _ => 0
    };


#if !BOZJA_CHECKS
    // Use only pre-existing presets. A hidden default can be inspected synchronously
    // without saving the visibility setting or overwriting any player strategy.
    internal interface ICombatPort
    {
        CombatPlayer Player();
        bool OwnsLogin(ulong owner)=>owner!=0 && Player().Self==owner;
        bool ExclusiveProvider();
        void Watch(bool on);
        void ResetLocalTarget() { }
        bool Changed { get; }
        string? Active();
        bool ForcedOff();
        string? Preset(string name);
        bool HideDefaults(bool? set=null) => false;
        bool Set(string name);
        bool Clear();
        bool Pull(uint job);
        string? Focus(Role role);
        bool BossPresent();
        bool HoldParry(long now,string preset) => false;
        void Sustain(long now) { }
        // True while a prison requires direct handling. Never infer a hit from UseAction.
        bool GuardPrison(ulong owner, string preset, Func<bool> canAct) => false;
    }

    internal readonly record struct CombatPlayer(
        ulong Self, uint Zone, uint Job, bool Ready, bool InCombat, bool Clash, bool OpeningTarget,
        bool Dead = false, bool BossInCombat = false);

    // Optional, read-only diagnostics. No observation participates in combat decisions.
    internal interface IContactEvidence
    {
        bool? Movement(string endpoint);
        void Trace(string message);
        void CheckSkippedSword();
    }

    private sealed class ContactWatch
    {
        private long nextSample, nextLog, nextSword;
        private (char Moving, char Navigating, char Requested, bool Paused)? last;
        internal void Reset()
        {
            nextSample = nextLog = nextSword = 0;
            last = null;
        }
        private static char Flag(IContactEvidence source, string endpoint)
        {
            try { return source.Movement(endpoint) switch { true => '1', false => '0', _ => '?' }; }
            catch (Exception) { return '?'; }
        }
        internal void Movement(ICombatPort port, long now, bool paused)
        {
            if (now < nextSample || port is not IContactEvidence source) return;
            nextSample = now + 600;
            char moving = Flag(source, "BossMod.Movement.IsMoving");
            char navigating = Flag(source, "BossMod.AI.IsNavigating");
            char requested = Flag(source, "BossMod.Movement.IsMoveRequested");
            if (moving == '?' || navigating == '?' || requested == '?') nextSample = now + 2_000;
            var current = (moving, navigating, requested, paused);
            if (now < nextLog && last == current) return;
            nextLog = now + 4_000;
            last = current;
            try
            {
                source.Trace($"contact-watch paused={paused} IsMoving={moving} IsNavigating={navigating} IsMoveRequested={requested}");
            }
            catch (Exception) { }
        }
        internal void MissedFocus(ICombatPort port, long now)
        {
            if (now < nextSword || port is not IContactEvidence source) return;
            nextSword = now + 2_000;
            try { source.CheckSkippedSword(); }
            catch (Exception) { }
        }
    }

    internal static int CombatPriority(Role role, uint data, uint name, bool targetable, bool alive)
    {
        if (!targetable || !alive || role is not (Role.Catch or Role.Damage)) return 0;
        return data switch
        {
            // Both sword objects exist before the pull. Never choose an untargetable copy.
            11595 when name == 9355 && role == Role.Damage => 5,
            11598 => 4, // Confines of Memory
            11692 => 3, // Gunshield
            11596 => 2, // Magitek Turret I
            11589 when name == 9341 => 1,
            _ => 0
        };
    }

    // Tomahawk is a 20-yalm GCD. Only allow a short native queue window and
    // one request per object, even if the active combat provider consumed it.
    // Coarse range between both hitboxes. Native action status remains authoritative.
    internal static bool PrisonWindow(ulong id, ulong sent, float distanceSq, float remaining,
        bool queued, float animationLock, float selfRadius = 0, float targetRadius = 0)
    {
        float reach = 20f + selfRadius + targetRadius;
        float reachSq = reach * reach;
        return id is not (0 or 0xE0000000) && id != sent && selfRadius >= 0 && targetRadius >= 0 &&
            float.IsFinite(reachSq) && distanceSq >= 0 && distanceSq <= reachSq &&
            remaining is >= 0 and <= 0.35f && !queued && animationLock == 0;
    }

    // Anchor to the 19673 cast start, not the first frame this client saw it.
    // In six full rounds, 19675/19676 resolved at +26.25..26.42 and 680 at +27.16..27.34.
    // No guaranteed counter: 19677 is a response to an attack during the parry.
    internal sealed class ParryWindow
    {
        private ulong source;
        private long? charge;
        internal bool Holding { get; private set; }
        internal void Reset(){ source=0;charge=null;Holding=false; }
        internal bool Blocks(ulong id)=>Holding && source==id;
        internal bool Update(long now,ulong id,uint cast,float elapsed,float total,bool active)
        {
            if(id is 0 or 0xE0000000){Reset();return false;}
            if(id!=source){Reset();source=id;}
            // Live status wins even when entering mid-mechanic or when the forecast expired.
            if(active){charge=null;return Holding=true;}
            if(cast is 19671 or 19672)charge=null;
            if(cast==19673 && float.IsFinite(elapsed) && total is >=3.5f and <=6f &&
               elapsed>=0 && elapsed<=total)
            {
                // A late cast progress update may improve the anchor, never slide it forward.
                long start=now-(long)MathF.Round(elapsed*1000);
                charge=charge is {} origin && now-origin<=6500?Math.Min(origin,start):start;
            }
            if(charge is {} at && (now<at || now-at>=28_500))charge=null;
            return Holding=charge is {} due && now-due>=25_800;
        }
    }

    internal sealed class CombatController(ICombatPort port)
    {
#if !BOZJA_CHECKS
        internal CombatController() : this(new CombatGame()) { }
#endif
        private string? selected, definition;
        internal bool OutputOnly { get; set; }
        internal bool ExternalRotation { get; set; }
        private bool external, holdingBoss, wasClashing;
        internal bool AwaitingRaise { get; private set; }
        internal bool PureUnavailable { get; private set; }
        private const string BuiltIn="VBM Default";
        private string? reserved, reservedDefinition, prepared, preparedDefinition;
        private ulong reservedOwner, visibilityOwner;
        private string? missedPreset;
        private bool restoringVisibility, readOnlyProbe;
        private volatile bool loginRevoked;
        internal void RevokeLogin(){loginRevoked=true;cancelled=true;}
        private bool CanWrite(ulong owner)=>!loginRevoked && !port.Changed &&
            port.ExclusiveProvider() && port.OwnsLogin(owner) && !loginRevoked && !port.Changed;
        private static bool Pure(string json)
        {
            // A positive job rotation is also required by HasRotation. Unknown modules
            // may issue movement commands. Do not rely on the name or a translated label.
            using var doc=System.Text.Json.JsonDocument.Parse(json);
            foreach(var module in doc.RootElement.GetProperty("Modules").EnumerateObject())
            {
                if(module.Value.ValueKind!=System.Text.Json.JsonValueKind.Array)return false;
                bool known=false;
                for(uint id=19;id<=42;++id)
                {
                    if(JobCode(id) is not { } code)continue;
                    if(module.NameEquals("BossMod.Autorotation.xan."+code) ||
                       module.NameEquals("BossMod.Autorotation.Veyn"+code) ||
                       module.NameEquals("BossMod.Autorotation.akechi.Akechi"+code))
                    {known=true;break;}
                }
                if(!known)return false;
            }
            return true;
        }

        // Keep the temporary visibility within this call. A failed setter can
        // still have taken effect. Re-read before one bounded recovery attempt.
        private void RestoreVisibility(ulong owner)
        {
            for(int attempt=0;attempt<2;++attempt)
            {
                if(!CanWrite(owner))break;
                try
                {
                    if(!port.HideDefaults())
                    {
                        if(!CanWrite(owner))break;
                        port.HideDefaults(true);
                    }
                    if(CanWrite(owner) && port.HideDefaults()){restoringVisibility=false;return;}
                }
                catch { /* No further write unless the same owner and current value are confirmed. */ }
            }
            throw new InvalidOperationException("默认预设可见性归还待核对");
        }
        private T Visible<T>(string name,Func<T> action)
        {
            if(!OutputOnly || readOnlyProbe || !string.Equals(name,BuiltIn,StringComparison.OrdinalIgnoreCase) ||
               port.Preset(name)!=null || !port.HideDefaults())return action();
            if(restoringVisibility)throw new InvalidOperationException("默认预设可见性待核对");
            visibilityOwner=port.Player().Self;
            if(!CanWrite(visibilityOwner))
                throw new InvalidOperationException("默认预设可见性待核对");
            restoringVisibility=true;
            try
            {
                if(port.HideDefaults(false))throw new InvalidOperationException("默认预设不可见");
                return action();
            }
            finally { RestoreVisibility(visibilityOwner); }
        }

        // Park an active player preset across the entire duty. The AI-off command
        // may have cleared it already. A non-null replacement always belongs to someone else.
        internal bool ReserveOutput(string requested,string? original,ulong owner,out string reason)
        {
            OutputOnly=true;
            var player=port.Player();
            reason=Check(requested,player.Job,out var chosen,out var entryForJob,out _);
            if(reason.Length!=0 || owner==0 || player.Self!=owner || port.Active()!=original)return false;
            prepared=chosen;preparedDefinition=entryForJob;
            if(original==null)return true;
            var entry=Visible(original,()=>port.Preset(original));
            if(entry==null || port.Active()!=original || port.ForcedOff())
            {reason="原有预设无法核对，未切换";return false;}
            reserved=original;reservedDefinition=entry;reservedOwner=owner;
            return true;
        }

        internal bool RestoreOutput(bool sameProvider,ulong owner)
        {
            prepared=preparedDefinition=null;
            if(reserved is not { } old)return !restoringVisibility;
            reserved=null;
            // Dropping write authority must retain the original name for manual verification.
            missedPreset=old;
            bool previouslyPending=unfinished;
            unfinished=true;
            if(!sameProvider || reservedOwner!=owner || owner==0 || !CanWrite(owner) ||
               port.ForcedOff() || previouslyPending || owns || Running)return false;
            var current=port.Active();
            bool ok=current!=null ? current==old : Visible(old,()=>port.Preset(old)==reservedDefinition &&
                port.Active()==null && !port.Changed && !port.ForcedOff() && CanWrite(owner) &&
                port.Set(old) && !port.Changed && port.Active()==old);
            if(ok){unfinished=false;missedPreset=null;}
            return ok;
        }

        // Once the live lease is gone, Session is the sole owner of this review.
        // It survives activation changes without retaining a port or a write capability.
        internal (ulong Owner,bool CheckPreset,string? Preset,bool Hidden)? DetachMovementRelease()
        {
            if(!PendingRelease || Running || watching || owns)return null;
            var original=reserved??missedPreset;
            var owner=original!=null?reservedOwner:unfinished?self:visibilityOwner;
            if(owner==0)return null;
            var pending=(owner,unfinished || original!=null,original,restoringVisibility);
            reserved=reservedDefinition=prepared=preparedDefinition=missedPreset=null;
            unfinished=restoringVisibility=false;
            return pending;
        }
        internal bool ReadReleasedOutput(ulong owner,bool checkPreset,string? preset,bool hidden)
        {
            // No Visible(), Watch(), configuration setters, or preset selection here.
            bool Available()=>!loginRevoked && !Running && !watching && !PendingRelease &&
                port.OwnsLogin(owner) && port.ExclusiveProvider();
            return Available() && (!checkPreset || port.Active()==preset) &&
                (!hidden || port.HideDefaults()) && Available();
        }
        private bool watching, owns, engaged, unfinished, paused, borrowed;
        internal bool ContactPause=>Running && paused;
        private readonly ContactWatch observation = new();
        private volatile bool cancelled;
        internal void RequestCancel() => cancelled = true;
        private Role role;
        private ulong self;
        private uint job;
        private long deadline, nextVerify, nextFocus;

        internal bool Running { get; private set; }
        internal bool Failed { get; private set; }
        internal string Status { get; private set; } = "未接管战斗";
        internal bool SawCombat { get; private set; }
        internal string? LastTarget { get; private set; }
        internal string? VerifiedPreset { get; private set; }
        internal bool PendingRelease => unfinished || owns || restoringVisibility || reserved!=null;

        private static string? JobCode(uint id) => id switch
        {
            19 => "PLD", 20 => "MNK", 21 => "WAR", 22 => "DRG", 23 => "BRD",
            24 => "WHM", 25 => "BLM", 27 => "SMN", 28 => "SCH", 30 => "NIN",
            31 => "MCH", 32 => "DRK", 33 => "AST", 34 => "SAM", 35 => "RDM",
            36 => "BLU", 37 => "GNB", 38 => "DNC", 39 => "RPR", 40 => "SGE",
            41 => "VPR", 42 => "PCT", _ => null
        };

        internal static bool HasRotation(string? json, string name, uint job)
            => HasRotation(json, name, job, out _);

        private static bool HasRotation(string? json, string name, uint job, out string actual)
        {
            actual = "";
            if (string.IsNullOrWhiteSpace(json) || JobCode(job) is not { } code) return false;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("Name", out var label) || label.GetString() is not { } canonical ||
                    !string.Equals(name, canonical, StringComparison.CurrentCultureIgnoreCase)) return false;
                actual = canonical;
                return root.TryGetProperty("Modules", out var modules) &&
                    (modules.TryGetProperty("BossMod.Autorotation.xan." + code, out var rotation) ||
                     modules.TryGetProperty("BossMod.Autorotation.Veyn" + code, out rotation) ||
                     modules.TryGetProperty("BossMod.Autorotation.akechi.Akechi" + code, out rotation)) &&
                    rotation.ValueKind == System.Text.Json.JsonValueKind.Array;
            }
            catch (System.Text.Json.JsonException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        private string Check(string preset, uint currentJob, out string name, out string? json, out bool wasActive)
        {
            PureUnavailable=false;
            name = ""; json = null; wasActive = false;
            if (!port.ExclusiveProvider()) return "请只加载 BossModReborn，原版 BossMod 共用接口";
            if (port.ForcedOff()) return "BossModReborn 已强制停用，保留原状";
            var active = port.Active();
            if(OutputOnly)
            {
                var fallback=currentJob is 19 or 21 or 32 or 37 ? "FRENRIDER - TANK" : "FRENRIDER - RANGED";
                if(prepared!=null)
                {
                    if((active!=null && (!Running || active!=prepared)) ||
                       !HasRotation(preparedDefinition,prepared,currentJob))
                        return "本轮纯输出预设或职业已变化";
                    name=prepared;json=preparedDefinition;
                    return "";
                }
                foreach(var candidate in new[]{active,preset.Trim(),BuiltIn,"Relicable Combat",fallback}
                    .OfType<string>().Where(n=>!string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var label=candidate;
                    var entry=Visible(label,()=>port.Preset(label));
                    if(entry==null || !HasRotation(entry,label,currentJob,out var actual) || !Pure(entry))continue;
                    name=actual;json=entry;
                    wasActive=active==actual;
                    return "";
                }
                PureUnavailable=true;
                return "未找到当前职业的纯输出预设，自走模式不会启用带自动移动的预设";
            }
            if (active != null && !string.IsNullOrWhiteSpace(preset) &&
                !string.Equals(active, preset.Trim(), StringComparison.CurrentCultureIgnoreCase))
                return "正在使用其他战斗预设，未切换";
            string[] choices = active != null ? [active] :
                !string.IsNullOrWhiteSpace(preset) ? [preset.Trim()] :
                ["VBM Default", "Relicable Combat", currentJob is 19 or 21 or 32 or 37 ? "FRENRIDER - TANK" : "FRENRIDER - RANGED"];
            foreach (var candidate in choices)
            {
                var entry = port.Preset(candidate);
                if (!HasRotation(entry, candidate, currentJob, out var actual)) continue;
                wasActive = active != null;
                name = actual;
                json = entry;
                return "";
            }
            return $"未找到可用的 {JobCode(currentJob) ?? "当前职业"} 循环，检查预设是否隐藏或仅用于移动";
        }

        // Safe for a pre-queue check on the framework thread. Does not select a preset.
        internal bool Probe(string preset, out string reason, bool readOnly=false)
        {
            PureUnavailable=false;
            readOnlyProbe=readOnly;
            try
            {
                VerifiedPreset = null;
                var player = port.Player();
                if(ExternalRotation)
                {
                    reason=unfinished || restoringVisibility || watching || reserved!=null || prepared!=null ?
                        "上次预设归还待核对" : player.Self==0 || player.Job==0 ? "等待角色与职业" :
                        !OutputOnly && !port.ExclusiveProvider() ? "选择 BMR 走位需要单独启用 BossModReborn，或改用内置走位" : "";
                    return reason.Length==0;
                }
                string candidate = "";
                reason = unfinished || restoringVisibility ? "上次战斗预设或默认可见性归还待核对" :
                    player.Self == 0 || player.Job == 0 ? "等待角色与职业" :
                    Check(preset, player.Job, out candidate, out _, out _);
                if (reason.Length == 0) VerifiedPreset = candidate;
                return reason.Length == 0;
            }
            catch (Exception ex) { reason = (ExternalRotation?"角色或走位来源未确认 ":"无法读取 BossModReborn ") + ex.GetType().Name; return false; }
            finally {readOnlyProbe=false;}
        }

        // The local round has reached the center and selected Varis. No peer controls our pull.
        internal bool Begin(Role selectedRole, string preset)
            => BeginAt(selectedRole, preset, Environment.TickCount64);

        internal bool BeginAt(Role selectedRole, string preset, long now)
        {
            if (Running || unfinished || restoringVisibility) return false;
            if(ExternalRotation && (watching || prepared!=null || reserved!=null || owns))return false;
            AwaitingRaise=wasClashing=false;
            external=ExternalRotation;
            cancelled = false;
            Failed = SawCombat = engaged = paused = holdingBoss = borrowed = false;
            observation.Reset();
            LastTarget = null;
            nextFocus = nextVerify = 0;
            try
            {
                var player = port.Player();
                if (!player.Ready || player.Dead || player.Self == 0 || player.Job == 0 || player.Zone != Territory || !player.OpeningTarget ||
                    selectedRole is not (Role.Catch or Role.Damage))
                    return Stop("开场条件改变，未发起战斗");
                self = player.Self;
                job = player.Job;
                role = selectedRole;
                if(external)
                {
                    // The player owns every attack, including the opener and parry pause.
                    // Keep target selection, interaction and independent defensive options.
                    port.ResetLocalTarget();
                    if(cancelled)return Stop("已中止");
                    Running=true;
                    deadline=now+15_000;
                    Status="已选中首领，请自行开怪。招架时停手。";
                    return true;
                }
                port.Watch(true);
                watching = true;
                var issue = Check(preset, job, out selected, out definition, out borrowed);
                if (issue.Length > 0) return Stop(issue);
                if (cancelled) return Stop("已中止");
                Running = true;
                deadline = now + 15_000;
                if (!Engage()) return false;
                if (cancelled || !Running) return Stop("已中止");
                // Auto-aggro can happen while walking or synchronously during SetActive.
                var fresh = port.Player();
                if (cancelled || !Running) return Stop("已中止");
                if (fresh.Self != self || fresh.Zone != Territory || fresh.Job != job || port.Changed)
                    return Stop("首击前角色或战斗插件改变");
                if (fresh.Dead) return true; // Tick handles local death before DutyWiped.
                if (!fresh.Ready) return Stop("首击前角色状态改变");
                if (player.InCombat || player.BossInCombat || fresh.InCombat || fresh.BossInCombat)
                {
                    Status = fresh.InCombat ? "已加入战斗，预设 " + selected : "瓦厉斯已进战，等待本地进战";
                    return true;
                }
                // Only this local actor may request one first action on its verified target.
                Status = fresh.OpeningTarget && port.Pull(job)
                    ? "已发起开怪，等待进战" : "预设已就绪，等待进战";
                return true;
            }
            catch (Exception ex) { return Stop("无法启动战斗 " + ex.GetType().Name); }
        }

        // SwitchToFollow in BMR 7.5.6.17 calls SwitchToIdle, clearing Autorot.Preset.
        // The host calls this once on a confirmed AI off -> on transition. Never
        // recover a borrowed choice, a force-disable or a later manual clear.
        internal bool HandoffOutput(Func<bool> stillOurs)
        {
            if(!OutputOnly || unfinished || restoringVisibility || prepared==null || port.Changed ||
               !port.ExclusiveProvider() || port.ForcedOff() || !stillOurs())return false;
            if(!Running || paused)return port.Active()==null;
            if(cancelled || !engaged || !owns || borrowed || selected!=prepared ||
               definition!=preparedDefinition || definition==null)return false;
            var p=port.Player();
            if(p.Self!=self || p.Zone!=Territory || p.Job!=job)return false;
            if(p.Dead || SawCombat && !p.InCombat && !p.BossInCombat)
                return End() && port.Active()==null;
            if(!p.Ready)return false;
            if(port.Active() is { } active)
                return active==selected && Visible(prepared,()=>port.Preset(prepared!)==definition);
            // A missing boss or a live clash must never restart output during a clash.
            if(role==Role.Catch && (p.Clash || !port.BossPresent()))
            {
                owns=engaged=false;
                paused=true;
                return true;
            }
            if(p.Clash)return false;
            owns=engaged=false;
            return Visible(prepared,()=>stillOurs() && !cancelled && Running && EngageVisible());
        }

        private bool Engage() => selected!=null && Visible(selected,EngageVisible);

        private bool EngageVisible()
        {
            if (cancelled || selected == null || port.Changed || !port.ExclusiveProvider() || port.ForcedOff() ||
                port.Preset(selected) != definition)
                return Stop("战斗接口或预设已更改");
            var before = port.Active();
            if (before != (borrowed ? selected : null)) return Stop("战斗预设已由其他功能切换");
            if (before == null)
            {
                // Record the potential change before dispatch so an exception after applying
                // the request still leads to a guarded read-back and release.
                if (cancelled || !Running) return Stop("已中止");
                if (!CanWrite(self)) return Stop("角色或战斗插件已变化");
                owns = true;
                if (!port.Set(selected))
                {
                    owns = false; // A rejected Set must not clear someone else's selection.
                    return Stop("战斗预设启动未确认");
                }
            }
            if (cancelled || !Running || port.Changed || port.Active() != selected || port.ForcedOff() || cancelled)
                return Stop("战斗预设读回不一致");
            engaged = true;
            Status = "战斗预设已确认";
            return true;
        }

        // The session rechecks the live duty, team and movement owner first.
        // Resume the same attempt without an opener, new target or new preset choice.
        internal bool ResumeAfterDeath(Role expected,long now)
        {
            if(!AwaitingRaise || Running || Failed || cancelled || unfinished || restoringVisibility)return false;
            try
            {
                var player=port.Player();
                if(player.Self!=self || player.Zone!=Territory || player.Job!=job || expected!=role ||
                   external!=ExternalRotation || now>=deadline)
                    return Stop("复起时角色、职责、战斗来源或时限已变化");
                if(!player.Ready || player.Dead || !player.InCombat)return false;
                if(!external)
                {
                    if(selected==null || definition==null || port.Changed || !port.ExclusiveProvider() ||
                       port.ForcedOff() || port.Active()!=(borrowed?selected:null) ||
                       Visible(selected,()=>port.Preset(selected!))!=definition || port.Changed)
                        return Stop("复起时战斗预设已变化，保留当前选择");
                    if(cancelled || !AwaitingRaise)return false;
                    port.Watch(true);
                    watching=true;
                }
                if(cancelled || !AwaitingRaise)return Stop("已中止");
                engaged=holdingBoss=wasClashing=false;
                paused=role==Role.Catch && !borrowed && (player.Clash || !port.BossPresent());
                if(cancelled || !AwaitingRaise)return Stop("已中止");
                observation.Reset();
                LastTarget=null;
                nextFocus=nextVerify=0;
                AwaitingRaise=false;
                Running=true;
                Status=external?"复起后继续战斗，使用外置输出":"复起后继续本场战斗";
                return true;
            }
            catch(Exception ex){return Stop("复起时战斗状态未确认 "+ex.GetType().Name);}
        }

        internal void Tick() => TickAt(Environment.TickCount64);

        internal void TickAt(long now)
        {
            if (!Running) return;
            try
            {
                var player = port.Player();
                if (cancelled) { Stop("已中止"); return; }
                if (player.Zone != Territory || player.Self != self || player.Job != job || !external && port.Changed)
                {
                    Stop("角色、副本或战斗插件状态改变");
                    return;
                }
                // Actor death can precede DutyWiped. Release our own preset and keep the
                // session armed for a real wipe/recommence or completion notification.
                if (player.Dead)
                {
                    if (Release(SawCombat || player.InCombat))
                        Status = AwaitingRaise ? "已阵亡，等待复起、团灭或通关" : "已阵亡，等待团灭或通关";
                    return;
                }
                if (!player.Ready) { Stop("角色状态不可用"); return; }
                if (now >= deadline)
                {
                    Stop(SawCombat ? "战斗超时" : "未能确认进战");
                    return;
                }
                if (!player.InCombat)
                {
                    if (SawCombat && !player.BossInCombat) End();
                    return;
                }
                if (!external && !engaged && !paused && !Engage()) return;
                if (!SawCombat)
                {
                    SawCombat = true;
                    deadline = now + 900_000;
                    Status = external?"已进战，使用外置输出":"已进战，预设 " + selected;
                }
                if (!external && now >= nextVerify)
                {
                    nextVerify = now + 800;
                    if (port.ForcedOff() || port.Active() != (paused ? null : selected))
                    {
                        Stop("预设不再生效，保留当前选择");
                        return;
                    }
                }
                if (cancelled || !Running) { Stop("已中止"); return; }
                if (!external && !player.Clash && !borrowed)
                {
                    bool hold=owns && engaged && !paused && selected!=null && port.HoldParry(now,selected);
                    if (!CanGuard()) return;
                    if (hold!=holdingBoss)
                    {
                        holdingBoss=hold;
                        LastTarget=null;
                        Status=hold?"瓦厉斯招架预警，暂缓对首领攻击":"招架结束，恢复选敌";
                        nextFocus=0;
                    }
                    // Keep normal add targeting, self-heals and interaction while Varis is excluded.
                    if (job==31) port.Sustain(now);
                    if (!CanGuard()) return;
                }
                if(external && role==Role.Catch && (now>=nextFocus || player.Clash))
                {
                    // This pauses our target changes only. No plugin owns the external preset.
                    bool contact=player.Clash || !port.BossPresent();
                    if(contact!=paused)
                    {
                        LastTarget=null;
                        if(!contact)Status="首领已现身，使用外置输出";
                    }
                    paused=contact;
                    if(contact)nextFocus=now+180;
                }
                if (!external && role == Role.Catch && (now >= nextFocus || player.Clash && owns))
                {
                    // Some player presets include NormalMovement. Yield the path before the
                    // five-second interaction window. Never suspend a pre-existing selection.
                    bool unavailable = player.Clash || !port.BossPresent();
                    if (unavailable && owns)
                    {
                        if (port.Changed || port.ForcedOff() || port.Active() != selected ||
                            selected == null || Visible(selected,()=>port.Preset(selected!)) != definition || port.Changed)
                        {
                            Stop("接刀前战斗预设已变化");
                            return;
                        }
                        // Clear is single-flight. If the transport fails after dispatch,
                        // release stays unresolved and End must not send another Clear.
                        if(!CanWrite(self)){Stop("接刀前角色或战斗插件已变化");return;}
                        owns = engaged = false;
                        unfinished = true;
                        _ = port.Clear();
                        if (port.Changed || port.Active() != null)
                        {
                            Stop("接刀前预设暂停未确认");
                            return;
                        }
                        unfinished = false;
                        paused = true;
                        Status = "已暂停临时战斗预设，等待接刀";
                    }
                    if (!unavailable && paused)
                    {
                        if (port.Active() != null) { Stop("玩家已切换战斗预设"); return; }
                        if (!Engage()) return;
                        paused = false;
                        LastTarget = null;
                    }
                    if (!player.Clash && unavailable) observation.Movement(port, now, paused);
                    else observation.Reset();
                    if (paused) nextFocus = now + 180;
                }
                if (cancelled || !Running) { Stop("已中止"); return; }
                if (player.Clash)
                {
                    wasClashing=true;
                    Status = "正在拼刀";
                    return;
                }
                if(wasClashing)
                {
                    wasClashing=false;
                    Status=paused?"拼刀已结束，等待首领现身":"拼刀已结束，继续战斗";
                }
                if (paused || now < nextFocus) return;
                nextFocus = now + 180;
                if (!external && role == Role.Catch && job == 21 && owns && selected != null &&
                    port.GuardPrison(self, selected, () => !cancelled && Running && owns))
                {
                    if (cancelled || !Running) return;
                    LastTarget = null;
                    Status = "记忆的牢狱可选，保留首领目标并检查飞斧";
                    return;
                }
                var target = port.Focus(role);
                if (role == Role.Damage && target == null) observation.MissedFocus(port, now);
                if (target != null && target != LastTarget)
                {
                    LastTarget = target;
                    Status = "已选中" + target;
                }
            }
            catch (Exception ex) { Stop("战斗操作中断 " + ex.GetType().Name); }
        }

        internal bool CanGuardShock(ulong actor,uint currentJob) =>
            Running && !cancelled && !paused && !unfinished &&
            actor!=0 && actor==self && currentJob==job && ShockAction(job)!=0 &&
            (external?SawCombat:engaged && selected!=null && !port.Changed &&
             port.ExclusiveProvider() && !port.ForcedOff() && port.Active()==selected && !port.Changed) &&
            !cancelled && Running;

        private bool CanGuard()
        {
            if (cancelled || !Running || port.Changed) return Stop("角色或战斗控制已变化");
            return true;
        }
        private bool Stop(string error)
        {
            Failed = true;
            Status = error;
            End();
            return false;
        }

        // Calls after a completed release are no-ops. An uncertain write or release
        // cannot be replayed against a different provider or a new character.
        internal bool End()=>Release(false);

        private bool Release(bool resume)
        {
            AwaitingRaise=false;
            if (!Running && !watching)
            {
                selected=definition=null;
                external=false;
                return !unfinished;
            }
            Running = false;
            if(external)
            {
                external=AwaitingRaise=resume && !cancelled && !Failed;
                paused=false;
                if(!Failed)Status="战斗结束，外置输出由玩家管理";
                return !unfinished;
            }
            bool restored = !owns && !unfinished;
            try
            {
                if (owns && CanWrite(self))
                {
                    var current = port.Active();
                    if (current != selected || port.ForcedOff())
                    {
                        // A clear that we did not issue is not permission to set it again.
                        resume=false;
                        restored = true; // BMR auto-clear, force-disable, or a newer user selection.
                        if (!Failed) Status = "战斗结束，保留当前预设状态";
                    }
                    else if (selected != null && Visible(selected,()=>port.Preset(selected!)) == definition && CanWrite(self) &&
                        port.Active()==selected && !port.ForcedOff() && CanWrite(self))
                    {
                        _ = port.Clear();
                        restored = !port.Changed && port.Active() == null;
                        if (restored && !Failed) Status = "战斗结束，临时预设已关闭";
                    }
                }
                else if (!owns && !Failed) Status = "战斗结束，未改动原有预设";
            }
            catch (Exception) { restored = false; }
            finally
            {
                owns = false;
                if (watching)
                {
                    try { port.Watch(false); }
                    catch (Exception) { restored = false; }
                    watching = false;
                }
                AwaitingRaise=restored && resume && !cancelled && !Failed;
                if(!AwaitingRaise)selected = definition = null;
            }
            if (!restored)
            {
                unfinished = Failed = true;
                Status = "临时战斗预设归还待核对";
            }
            return restored;
        }
    }

#if !BOZJA_CHECKS
    private sealed class CombatGame : ICombatPort, IContactEvidence
    {
        public bool? Movement(string endpoint) => changed ? null :
            DalamudServices.PluginInterface.GetIpcSubscriber<bool>(endpoint).InvokeFunc();
        public void Trace(string message) =>
            DebugOutput.Info($"[BozjaDuo {Revision}] {message}");
        public void CheckSkippedSword()
        {
            if (changed) return;
            var current = TargetManager.Target;
            foreach (var obj in DalamudServices.ObjectTable)
            {
                if (obj is not IBattleNPC npc || !Live(npc) ||
                    CombatPriority(Role.Damage, npc.DataID, npc.NameID, true, true) != 5) continue;
                if (current?.GameObjectID == npc.GameObjectID) return;
                bool protectedTarget = current != null && current.IsValid() && current.IsTargetable &&
                    (current is not IBattleNPC other || other.DataID is not (11589 or 11595 or 11596 or 11598 or 11692));
                Trace($"sword-visible selected=false protectedTarget={protectedTarget}");
                return;
            }
        }
        private volatile bool changed;
        public bool Changed => changed;
        public bool OwnsLogin(ulong owner)=>owner!=0 && DalamudServices.ClientState.IsLoggedIn &&
            !DalamudServices.IsUnloading && !DalamudServices.Framework.IsFrameworkUnloading &&
            DalamudServices.Framework.IsInFrameworkUpdateThread && DalamudServices.PlayerState.IsLoaded &&
            DalamudServices.PlayerState.ContentId==owner;
        public void ResetLocalTarget(){changed=false;ResetParry();prisonRequest=0;}
        internal bool NoMovementProvider()
        {
            foreach(var plugin in DalamudServices.PluginInterface.InstalledPlugins)
                if(plugin.IsLoaded && plugin.InternalName is "BossMod" or "BossModReborn")return false;
            return true;
        }
        public bool ExclusiveProvider()
        {
            int providers = 0;
            foreach (var plugin in DalamudServices.PluginInterface.InstalledPlugins)
            {
                if (!plugin.IsLoaded) continue;
                if (plugin.InternalName == "BossMod") return false;
                if (plugin.InternalName == "BossModReborn") ++providers;
            }
            return providers == 1;
        }
        private void OnChange(Dalamud.Plugin.IActivePluginsChangedEventArgs args)
        {
            foreach (var name in args.AffectedInternalNames)
                if (name is "BossMod" or "BossModReborn") changed = true;
        }
        public void Watch(bool on)
        {
            if (on)
            {
                prisonRequest = 0;
                ResetParry();
                changed = false;
                DalamudServices.PluginInterface.ActivePluginsChanged += OnChange;
            }
            else DalamudServices.PluginInterface.ActivePluginsChanged -= OnChange;
        }
        private static T ReadPreset<T>(string method) =>
            DalamudServices.PluginInterface.GetIpcSubscriber<T>("BossMod.Presets." + method).InvokeFunc();
        public string? Active() => ReadPreset<string?>("GetActive");
        public bool ForcedOff() => ReadPreset<bool>("GetForceDisabled");
        public string? Preset(string name) => DalamudServices.PluginInterface
            .GetIpcSubscriber<string, string?>("BossMod.Presets.Get").InvokeFunc(name);
        public bool HideDefaults(bool? set=null)
        {
            var api=DalamudServices.PluginInterface.GetIpcSubscriber<List<string>,bool,List<string>>("BossMod.Configuration");
            if(set.HasValue)
                api.InvokeFunc(["AutorotationConfig","HideDefaultPresets",set.Value?"true":"false"],false);
            var reply=api.InvokeFunc(["AutorotationConfig","HideDefaultPresets"],false);
            if(reply is not [var raw] || !bool.TryParse(raw,out var value))
                throw new InvalidOperationException("默认预设可见性读取失败");
            return value;
        }
        public bool Set(string name) => !changed && DalamudServices.PluginInterface
            .GetIpcSubscriber<string, bool>("BossMod.Presets.SetActive").InvokeFunc(name);
        public bool Clear() => !changed && ReadPreset<bool>("ClearActive");

        private static bool Live(IBattleNPC npc) =>
            npc.IsValid() && npc.ObjectKind == ObjectKind.BattleNpc && npc.IsTargetable &&
            !npc.IsDead && npc.CurrentHp > 0;
        private static bool Varis(IBattleNPC npc) =>
            Live(npc) && Boss(npc.DataID, npc.NameID, true, true);
        public CombatPlayer Player()
        {
            var player = DalamudServices.ObjectTable.LocalPlayer;
            var cond = DalamudServices.Condition;
            bool valid = player != null && player.IsValid() &&
                !cond[ConditionFlag.BetweenAreas] && !cond[ConditionFlag.BetweenAreas51];
            bool dead = valid && (player!.IsDead || player.CurrentHp == 0);
            bool ready = valid && !dead;
            var npc = ready ? TargetManager.Target as IBattleNPC : null;
            bool varis = npc != null && Varis(npc);
            // Center matters for the first selection. A live fight can later displace us.
            bool opening = varis && Vector3.DistanceSquared(player!.Position, Center) <= 2.25f;
            bool bossInCombat = varis && (npc!.StatusFlags & StatusFlags.InCombat) != 0;
            return new(DalamudServices.PlayerState.ContentId, DalamudServices.ClientState.TerritoryType,
                DalamudServices.PlayerState.ClassJob.RowId, ready, cond[ConditionFlag.InCombat],
                ready && player!.StatusList.HasStatus(1271), opening, dead, bossInCombat);
        }
        public unsafe bool Pull(uint job)
        {
            var player = Player();
            var action = PullAction(job);
            if (changed || player.Zone != Territory || player.InCombat || player.BossInCombat || !player.Ready || !player.OpeningTarget ||
                player.Job != job || action == 0 || TargetManager.Target is not IBattleNPC npc || !Varis(npc)) return false;
            var manager = FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance();
            if (manager == null) return false;
            action = manager->GetAdjustedActionId(action);
            const FFXIVClientStructs.FFXIV.Client.Game.ActionType type = FFXIVClientStructs.FFXIV.Client.Game.ActionType.Action;
            return action != 0 && manager->GetActionStatus(type, action, npc.GameObjectID) == 0 &&
                !changed && !DalamudServices.Condition[ConditionFlag.InCombat] &&
                (npc.StatusFlags & StatusFlags.InCombat) == 0 && manager->UseAction(type, action, npc.GameObjectID);
        }
        private long nextHelp;
        private ulong prisonRequest;
        public unsafe bool GuardPrison(ulong owner, string preset, Func<bool> canAct)
        {
            // Keep the boss selected. BMR may restore it immediately and may apply
            // a mouseover override if UseAction points at the current hard target.
            if (changed || TargetManager.Target is not IBattleNPC boss || !Varis(boss)) return false;
            foreach (var obj in DalamudServices.ObjectTable)
            {
                if (obj is not IBattleNPC jail || jail.DataID != 11598 || jail.NameID != 9342 || !Live(jail)) continue;
                var id = jail.GameObjectID;
                if (id == prisonRequest || id == boss.GameObjectID || (boss.StatusFlags & StatusFlags.InCombat) == 0 ||
                    GameState.ContentFinderCondition != DutyPort.FinderId || GameState.IsDutyCompleted) return true;
                var p = DalamudServices.ObjectTable.LocalPlayer;
                if (p == null || !p.IsValid() || p.IsDead || p.CurrentHp == 0 || p.IsCasting ||
                    p.StatusList.HasStatus(1271) || p.StatusList.HasStatus(2285)) return true;
                const BzGame.ActionType type = BzGame.ActionType.Action;
                const uint tomahawk = 46;
                var am = BzGame.ActionManager.Instance();
                if (am == null || am->GetAdjustedActionId(tomahawk) != tomahawk) return true;
                float remaining = am->IsRecastTimerActive(type, tomahawk)
                    ? am->GetRecastTime(type, tomahawk) - am->GetRecastTimeElapsed(type, tomahawk) : 0;
                if (!PrisonWindow(id, prisonRequest, Vector3.DistanceSquared(p.Position, jail.Position),
                    remaining, am->ActionQueued, am->AnimationLock, p.HitboxRadius, jail.HitboxRadius)) return true;
                if (changed || ForcedOff() || Active() != preset) return true;
                var actor = Player();
                if (actor.Self != owner || actor.Zone != Territory || actor.Job != 21 || actor.Clash ||
                    !actor.InCombat || !actor.Ready || !actor.BossInCombat || !Live(jail) ||
                    jail.DataID != 11598 || jail.NameID != 9342 || jail.GameObjectID != id ||
                    TargetManager.Target?.GameObjectID != boss.GameObjectID || changed ||
                    GameState.IsDutyCompleted || am->ActionQueued || p.StatusList.HasStatus(2285) ||
                    am->GetActionStatus(type, tomahawk, id, remaining <= 0) != 0 || !canAct() || changed) return true;
                prisonRequest = id;
                bool result = am->UseAction(type, tomahawk, id);
                Trace($"牢狱飞斧已请求 对象={id:X} 返回={result} 等待解除拘束");
                return true;
            }
            return false;
        }

        public unsafe void Sustain(long now)
        {
            if (now<nextHelp || changed) return;
            nextHelp=now+250;
            var p=DalamudServices.ObjectTable.LocalPlayer;
            if (p==null || !p.IsValid() || p.IsDead || p.IsCasting || p.MaxHp==0 || p.CurrentHp==0 ||
                p.CurrentHp*100UL>p.MaxHp*65UL || p.StatusList.HasStatus(2285) ||
                !DalamudServices.Condition[ConditionFlag.InCombat] ||
                DalamudServices.PlayerState.ClassJob.RowId!=31 ||
                GameState.ContentFinderCondition!=DutyPort.FinderId) return;
            var m=BzGame.ActionManager.Instance();
            const BzGame.ActionType action=BzGame.ActionType.Action;
            if(m==null || m->AnimationLock>0 || m->GetAdjustedActionId(7541)!=7541 ||
                m->GetActionStatus(action,7541,p.GameObjectID)!=0 || changed) return;
            bool sent=m->UseAction(action,7541,p.GameObjectID);
            nextHelp=now+(sent?3000:800);
            Trace($"机工士内丹请求={sent} 当前体力={p.CurrentHp}/{p.MaxHp}");
        }
        public bool BossPresent()
        {
            foreach (var obj in DalamudServices.ObjectTable)
                if (obj is IBattleNPC npc && Varis(npc)) return true;
            return false;
        }
        private readonly ParryWindow parry=new();
        private bool parryManaged;
        private long nextShieldCheck;
        private void ResetParry(){parry.Reset();parryManaged=false;nextShieldCheck=0;}
        public bool HoldParry(long now,string preset)
        {
            if(changed)return false;
            parryManaged=true;
            var target=TargetManager.Target;
            var boss=target as IBattleNPC;
            if(boss==null || !Varis(boss))
            {
                // A secondary target must not hide the shield cast or force a retarget.
                if(now<nextShieldCheck)return parry.Holding;
                nextShieldCheck=now+75;
                boss=null;
                foreach(var obj in DalamudServices.ObjectTable)
                    if(obj is IBattleNPC v && Varis(v)){boss=v;break;}
                if(boss==null)return false; // A missing frame cannot erase an armed forecast.
            }
            bool casting=boss.IsCasting && boss.CastActionType==BzGame.ActionType.Action;
            bool active=boss.StatusList.HasStatus(680);
#if !BOZJA_CHECKS
            bool previous=parry.Holding;
#endif
            bool hold=parry.Update(now,boss.GameObjectID,casting?boss.CastActionID:0,
                casting?boss.CurrentCastTime:0,casting?boss.TotalCastTime:0,active);
            if(hold && target?.GameObjectID==boss.GameObjectID)
            {
                if(ForcedOff() || Active()!=preset || changed)
                    throw new InvalidOperationException("招架前输出已变更");
                if(TargetManager.Target?.GameObjectID==boss.GameObjectID)TargetManager.Target=null;
            }
#if !BOZJA_CHECKS
            if(previous!=hold)Trace(!hold?"招架保护结束":active?"首领招架 680，保留副目标":"19673 预警，提前停止选中首领");
#endif
            return hold;
        }
        public string? Focus(Role role)
        {
            var current = TargetManager.Target;
            if (current != null && current.IsValid() && current.IsTargetable &&
                (current is not IBattleNPC target || target.DataID is not (11589 or 11595 or 11596 or 11598 or 11692)))
                return null;
            int priority = 0;
            IBattleNPC? best = null;
            foreach (var obj in DalamudServices.ObjectTable)
            {
                if (obj is not IBattleNPC npc || !Live(npc)) continue;
                // Leave turret selection to damage players or the active provider.
                // Respect an already selected live turret instead of switching back.
                if (role == Role.Catch && npc.DataID == 11596 && current?.GameObjectID != npc.GameObjectID) continue;
                int score = CombatPriority(role, npc.DataID, npc.NameID, true, true);
                if(score==1 && parryManaged && (parry.Blocks(npc.GameObjectID) || npc.StatusList.HasStatus(680)))continue;
                if (score < priority || score == 0 || score == priority && current?.GameObjectID != npc.GameObjectID) continue;
                priority = score;
                best = npc;
            }
            if (best == null || changed || !Live(best)) return null;
            var id = best.GameObjectID;
            if (current?.GameObjectID != id) TargetManager.Target = best;
            if (TargetManager.Target?.GameObjectID != id) return null;
            return priority switch { 5 => "剑气", 4 => "拘束目标", 3 => "枪盾", 2 => "炮台", _ => "瓦厉斯" };
        }
    }
#endif

    private void DrawCollection(InventoryView? view, BozjaLoot.Decision? plan,int tab=0)
    {
        if (view is not { } inv || plan == null || inv.Character == 0 || plan.Owner != inv.Character)
        {
            ImGui.TextWrapped("等待 Omni 库存。");
            return;
        }
        int stale=inv.StaleGear(0);
        if(tab==0)
        {
            string gap=inv.StrictMissing>0 ? $"    缺 {inv.StrictMissing} 件" : "";
            ImGui.TextWrapped($"装备 {plan.Owned-stale}/85{gap}    背包空 {inv.BagFree} 格");
            if(stale>0)ImGui.TextWrapped($"有 {stale} 件只有旧记录，未勾选。请到「仓库」核对。");
            if(inv.StrictUnknown>0)ImGui.TextWrapped(L("ColNotice"));
            if(inv.ObservedScope && !inv.Complete && inv.RangeMissing>0)
                ImGui.TextWrapped($"仅查了部分仓库，{inv.RangeMissing} 件未查到，可能重复投点或开箱。");
            DrawJobGrid();
            if(BozjaLoot.Boxes.Any(id=>inv.BagCount(id)>0))DrawCofferJobs(inv,plan);
            return;
        }
        if(tab==1)
        {
            ImGui.TextWrapped($"背包空 {inv.BagFree} 格    查询于 {inv.SnapshotAt}");
            if(stale>0)ImGui.TextWrapped($"请重新打开{inv.RefreshStores(0)}，等 Omni 更新采集时间后点「核对库存」。");
            foreach(string line in inv.ScopeRows)ImGui.TextWrapped(line);
            if(inv.StrictUnknown>0)ImGui.TextWrapped("请在 Omni「物品查询」核对仓库记录。");
            return;
        }
        if(tab!=2)return;
        int? idols=inv.Total(BozjaLoot.Idol);
        string recorded=inv.CountComplete(BozjaLoot.Idol) ? $"全部记录 {Count(idols)}" :
            idols>0 ? $"已查到至少 {idols} 枚" : "总量未查全";
        ImGui.TextUnformatted($"{L("ColIdol")}    背包可用 {Count(inv.BagCount(BozjaLoot.Idol))}    {recorded}");
        Tip(BozjaLoot.Idol,idols);
        if(plan.Unknown==0 && inv.StaleGear(plan.TargetJobsMask)==0 && plan.Missing>0)
        {
            var goal=Rewards.Evaluate(plan,config.MinIdols,
                inv.ObservedScope || inv.CountComplete(BozjaLoot.Idol),inv.GoalsVerified(config.MinIdols));
            if(goal.ExchangeCost is >0)ImGui.TextWrapped($"换齐所选职业共需 {goal.ExchangeCost} 枚雕像。");
        }
        string card = L(inv.CardUnlocked switch { true => "ColLearned", false => "ColNotLearned", _ => "ColUnverified" });
        ImGui.TextUnformatted($"{L("ColCard")} ×{Count(plan.Cards)}  ·  {card}");
        Tip(BozjaLoot.Card, plan.Cards);
        int rows=inv.Found.Length+inv.FoundOutfits.Length;
        if(rows>0)
        {
            if(inv.FoundOutfits.Length>0)ImGui.TextWrapped("整套记录无法确认各部位，不计入单件数量。");
            if(!inv.Complete)ImGui.TextWrapped("部分仓库未查全，表中仅列出已查到的数量。");
            float rowHeight=ImGui.GetTextLineHeightWithSpacing();
            if(ImGui.BeginTable("##BozjaLocations",2,ImGuiTableFlags.ScrollY|ImGuiTableFlags.RowBg|ImGuiTableFlags.BordersInnerV,
                new Vector2(0, rowHeight*Math.Min(10,rows*2+2))))
            {
                try
                {
                    ImGui.TableSetupColumn("物品与数量",ImGuiTableColumnFlags.WidthStretch,1f);
                    ImGui.TableSetupColumn("存放位置",ImGuiTableColumnFlags.WidthStretch,1.45f);
                    ImGui.TableSetupScrollFreeze(0,1);
                    ImGui.TableHeadersRow();
                    foreach(var (item,job) in inv.FoundOutfits)Location(item,L("ColJob"+job)+"（整套）");
                    foreach(uint id in inv.Found)Location(id,L("ColItem"+id));
                }
                finally {ImGui.EndTable();}
            }
        }
        else ImGui.TextWrapped(inv.Complete?"没有找到相关物品。":"库存未查全，暂未查到相关物品。请到「仓库」核对。");
        void Location(uint id,string name)
        {
            ImGui.TableNextRow();ImGui.TableNextColumn();
            ImGui.TextWrapped($"{name} ×{inv.Observed(id)}");
            ImGui.TableNextColumn();ImGui.TextWrapped(inv.Locations(id)+(inv.NeedsRefresh(id)?" · 待复查":""));
        }
        string Count(int? n) => n is null or < 0 ? "—" : n.Value.ToString();
        void Tip(uint id, int? total)
        {
            if (!ImGui.IsItemHovered()) return;
            ImGui.BeginTooltip();
            try
            {
                ImGui.TextUnformatted(L("ColItem" + id));
                if(total is >=0)
                {
                    string label=inv.NeedsRefresh(id)?"上次记录":
                        id==BozjaLoot.Idol && !inv.CountComplete(id)?"至少持有":L("ColTotal");
                    ImGui.TextUnformatted($"{label} {total}    {L("ColBagCount")} {Count(inv.BagCount(id))}");
                }
                string where = inv.Locations(id);
                if (!string.IsNullOrWhiteSpace(where)) ImGui.TextUnformatted(where);
                else if (total is > 0) ImGui.TextUnformatted(L("ColNoLocation"));
                if(total is null or <0)
                    ImGui.TextUnformatted(inv.DresserSetOnly(id) ? "Omni 只有套装记录，无法判断单件。" : L("ColPartial"));
                else if(inv.ScopeNote(id) is {Length:>0} note)ImGui.TextWrapped(note);
            }
            finally { ImGui.EndTooltip(); }
        }

        void DrawJobGrid()
        {
            var (compact,width,height)=CollectionLayout(ImGui.GetContentRegionAvail(),ImGui.GetTextLineHeightWithSpacing());
            var flags = ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV |
                        ImGuiTableFlags.SizingStretchSame;
            if (!ImGui.BeginTable("##BozjaCollectionGrid", compact ? 6 : 7, flags, new Vector2(0, height), width)) return;
            try
            {
                ImGui.TableSetupColumn(compact ? "职业 / 开箱" : L("ColJob"), ImGuiTableColumnFlags.WidthStretch, compact ? 2.6f : 2f);
                if(!compact) ImGui.TableSetupColumn("开箱条件",ImGuiTableColumnFlags.WidthStretch,2.6f);
                ImGui.TableSetupColumn(L("ColHead"));
                ImGui.TableSetupColumn(L("ColBody"));
                ImGui.TableSetupColumn(L("ColHands"));
                ImGui.TableSetupColumn(L("ColLegs"));
                ImGui.TableSetupColumn(L("ColFeet"));
                ImGui.TableSetupScrollFreeze(compact ? 1 : 2, 3);
                ImGui.TableHeadersRow();
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(L("ColBox"));
                if(!compact) ImGui.TableNextColumn();
                foreach (uint box in BozjaLoot.Boxes)
                {
                    ImGui.TableNextColumn();
                    int? count = inv.BagCount(box);
                    ImGui.TextUnformatted(Count(count));
                    Tip(box, inv.Total(box));
                }
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(L("ColRoom"));
                if(!compact) ImGui.TableNextColumn();
                foreach (uint box in BozjaLoot.Boxes)
                {
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(Count(inv.FreeArmory(BozjaLoot.Gear(box, BozjaLoot.Jobs[0]))));
                }
                foreach (uint job in BozjaLoot.Jobs)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(L("ColJob" + job));
                    if(!compact) ImGui.TableNextColumn();
                    ImGui.TextWrapped(OpeningLabel(inv,job));
                    foreach (uint box in BozjaLoot.Boxes)
                    {
                        ImGui.TableNextColumn();
                        uint gear = BozjaLoot.Gear(box, job);
                        int? count = inv.Total(gear);
                        DrawGearMark(inv.NeedsRefresh(gear)?null:count);
                        Tip(gear, count);
                    }
                }
            }
            finally { ImGui.EndTable(); }
        }
    }

    // Leave a real, non-interactive ImGui item under the marker for the item tooltip.
    private static void DrawGearMark(int? count)
    {
        float size=ImGui.GetTextLineHeight();
        ImGui.Dummy(new Vector2(size));
        if(count is not >0 || !ImGui.IsItemVisible())return;
        var list=ImGui.GetWindowDrawList();
        Vector2 min=ImGui.GetItemRectMin();
        Vector2 At(float x,float y)=>min+new Vector2(x,y)*size;
        uint ink=ImGui.GetColorU32(ImGuiCol.Text);
        float stroke=MathF.Max(1f,size*.095f);
        list.AddRect(At(.08f,.08f),At(.92f,.92f),ink,size*.15f,MathF.Max(1f,size*.065f));
        list.AddLine(At(.24f,.50f),At(.43f,.69f),ink,stroke);
        list.AddLine(At(.43f,.69f),At(.77f,.32f),ink,stroke);
    }

    private static (bool Compact,float Width,float Height) CollectionLayout(Vector2 room,float line)
    {
        line=MathF.Max(1,line);
        bool compact=room.X<line*26;
        return (compact,MathF.Max(line*(compact?19:25),room.X-line*1.2f),line*Math.Clamp(.65f*room.Y/line,7f,12f));
    }

    private static string OpeningLabel(InventoryView inv,uint job)
    {
        if(job==inv.Job)return "当前职业";
        if(HasCofferWeapon(inv,job))return inv.CanSwitch(job)?"主手可用":"请保存套装";
        if(!inv.WeaponScan || !inv.WeaponIssues.TryGetValue(job,out string? issue) ||
            string.IsNullOrWhiteSpace(issue))return "请刷新";
        if(issue.Contains("尚未解锁"))return "未解锁";
        if(issue.Contains("尚未完成特职解锁任务"))return "未做职业任务";
        if(issue.Contains("缺少可用主手"))return "缺主手";
        if(issue.Contains("缺少对应灵魂水晶"))return "缺灵魂水晶";
        if(issue.Contains("已有主手最低要求"))return "等级不足";
        if(issue.Contains("不可装备"))return "主手不可用";
        if(issue.Contains("共用主手已穿戴"))return "请换主手";
        if(issue.Contains("多件同品质主手"))return "主手重复";
        return "请刷新";
    }

    private static bool HasCofferWeapon(InventoryView inv,uint job) =>
        inv.WeaponScan && inv.Weapons.ContainsKey(job);

    private void DrawCofferJobs(InventoryView inv,BozjaLoot.Decision plan)
    {
        if (inv.OriginIssue.Length>0)
            ImGui.TextWrapped("请先保存当前套装。");
        foreach (uint box in BozjaLoot.Boxes)
        {
            if (!(inv.BagCount(box)>0))continue;
            int missing=0,ready=0,pending=0;
            foreach (uint job in BozjaLoot.Jobs)
            {
                if(!BozjaLoot.TargetsJob(plan.TargetJobsMask,job))continue;
                uint gear=BozjaLoot.Gear(box,job);
                if(inv.NeedsRefresh(gear)){++pending;continue;}
                int? count=inv.Total(gear);
                if (count>0) continue;
                if (count!=0) { ++pending;continue; }
                ++missing;
                if (job==inv.Job || (HasCofferWeapon(inv,job) && inv.CanSwitch(job))) ++ready;
            }
            bool selected=plan.Box==box && plan.Action is (BozjaLoot.Step.Switch or BozjaLoot.Step.Open);
            string why=inv.Host.Length==0 ? "请先刷新仓库" :
                inv.BagCount(box)!=1 || !inv.Slots.ContainsKey(box) ? "请刷新背包" :
                plan.Action==BozjaLoot.Step.Unknown ? "请先刷新仓库" :
                missing==0 && pending>0 ? "请先刷新装备" :
                missing==0 ? "所选职业已有此部位" :
                ready==0 && !inv.WeaponScan ? "刷新主手后再开箱" :
                ready==0 ? "没有能开箱的职业" :
                plan.Action==BozjaLoot.Step.Full ? "背包空位不足" :
                inv.FreeArmory(BozjaLoot.Gear(box,BozjaLoot.Jobs[0]))<=0 ? "请检查对应兵装库空位" :
                selected ? $"可开出{L("ColItem"+plan.Item)}" :
                $"{ready} 个职业可开箱";
            ImGui.TextWrapped($"{L("ColItem"+box)}  ·  {why}");
        }
    }

    private sealed class Settings
    {
        // Preserve the historical property for the host. Unscoped Role alone cannot
        // identify this character when two processes share one Omni configuration.
        public Role Role { get; set; }
        public ulong Catcher { get; set; }
        public ulong TeamLeader { get; set; }
        public ulong[] Members { get; set; } = [];
        public int Reserve { get; set; } = 1;
        public bool CustomReserve { get; set; }
        internal void MigrateReserve()
        {
            // An old five may also be a player choice. Never lower a saved reserve.
            Reserve=Math.Clamp(Reserve,0,100);
        }
        internal bool LegacyReserve=>!CustomReserve && Reserve==5;
        public int Limit { get; set; } = 0;
        // Private implementation limits. Ignore values left in old Omni configurations.
        internal int GearRetries => 3;
        internal int GearTimeoutSeconds => 30;
        [System.Text.Json.Serialization.JsonIgnore] internal int MinIdols { get; set; }
        public Dictionary<ulong,int> Targets { get; set; } = new();
        internal int TargetJobsFor(ulong owner) => owner == 0 ? -1 : Targets?.GetValueOrDefault(owner) ?? 0;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        internal void SetTarget(ulong owner,int mask)
        {
            if(owner==0 || !BozjaLoot.ValidTargets(mask))return;
            Targets??=new();
            if(!BozjaLoot.Restricted(mask))Targets.Remove(owner);else Targets[owner]=mask;
        }
#endif
        public bool OpenCoffers { get; set; } = true;
        public bool OwnMovement { get; set; } = true; // 兼容旧配置，旧全局 false 不代表本角色选择了 BMR。
        public Dictionary<ulong,bool> SameComputer {get;set;}=new();
        internal bool ViaParty(ulong owner)=>owner==0 || SameComputer?.GetValueOrDefault(owner)!=true;
        internal void SetComputer(ulong owner,bool same)
        {
            if(owner==0)return;
            SameComputer??=new();
            if(same)SameComputer[owner]=true;
            else SameComputer.Remove(owner);
        }
        public Dictionary<ulong,bool> PlayerRotation {get;set;}=new();
        public Dictionary<ulong,bool> PlayerMovement {get;set;}=new();
        public Dictionary<ulong,bool> SkipRepair {get;set;}=new();
        // A missing preference never grants control of this character's rotation.
        internal bool External(ulong id)=>id==0 || PlayerRotation==null || !PlayerRotation.TryGetValue(id,out var own) || own;
        internal void SetExternal(ulong id,bool external)
        {
            if(id!=0)(PlayerRotation??=new())[id]=external;
        }
        internal bool Move(ulong id)=>id!=0 && PlayerMovement!=null && PlayerMovement.TryGetValue(id,out var own)?own:true;
        internal bool Repairs(ulong id)=>id!=0 && SkipRepair?.GetValueOrDefault(id)!=true;
        public bool GuardStack { get; set; } = true;
        public bool GuardShock { get; set; } = true;
        public string Preset { get; set; } = "";
        public Role For(Roster p)
        {
            if (Members == null || !p.HasLeader || p.Leader!=TeamLeader || !p.Contains(Catcher) || Members.Length!=p.Count) return Role.None;
            for (int i=0;i<p.Count;i++) if (Array.IndexOf(Members,p[i])<0) return Role.None;
            return Catcher==p.Self ? Role.Catch : Role.Damage;
        }
    }
    private Settings config = new();
    private Session? session;

    public override ModuleInfo Info { get; } = new()
    {
        Category = ModuleCategory.Combat,
        Author = "fire",
        ShowsAutoPathStatus = true
    };
    public override ModuleLocalization Localization { get; } = ModuleLocalization.Create(
        new Dictionary<string,string>
        {
            ["Title"]="理想中的系列 自动博兹雅堡垒追忆战",
            ["Description"]="装备可以进收藏柜 80级染色校服 自动完成老屁股歼殛战",
            ["Read"]="查看本机角色、队长和准备状态", ["Scan"]="检查拥有情况", ["Stop"]="立即停止并归还", ["Last"]="打完这次就结束", ["Worker"]="打工模式（本角色放弃本副本全部装备箱）",
            ["Roles"]="接刀位", ["Damage"]="输出位", ["Leader"]="队长", ["Member"]="队员", ["None"]="未指定",
            ["Solo"]="请选择一人接刀。队长由游戏队伍决定。每人选好分工后启动。",
            ["NoParty"]="未确认当前小队，请先组成 2 至 8 人队伍。",
            ["Start"]="只打一次", ["Farm"]="持续补缺", ["Ready"]="准备本轮", ["Rerun"]="检查并开箱",
            ["Open"]="出本自动开箱并换回原装",
            ["Limit"]="通关上限（0 刷到全员达标）", ["Reserve"]="预留背包空位",
            ["SuggestSpace"]="建议预留 {0} 格", ["SuggestSpaceKnown"]="还有 {0} 件需更新记录",
            ["OpenAfterDuty"]="出本自动开箱", ["OpenAfterDutyHelp"]="连刷时只开本轮获得的箱子。关闭后，拿到可开的箱子就停刷。",
            ["SpendIdols"]="使用雕像补齐缺的装备", ["SpendIdolsHelp"]="全队能换齐后，前往水晶都兑换已确认缺少的装备。",
            ["AutoRepairRun"]="刷取时自动修理", ["AutoRepairHelp"]="DR 自动修理已开时跳过。否则临时开启 Omni 自动修理，结束后恢复。",
            ["GuardShock"]="自动防击退", ["StockPending"]="正在核对 Omni 库存…",
            ["StockRetry"]="库存读取失败，可在「装备」页刷新。",
            ["AutoQteOff"]="接刀自动连按需开启 DR「自动完成动态演练」。",
            ["AutoQteNoDr"]="接刀自动连按需加载 DR 并开启「自动完成动态演练」。",
            ["AutoQteUnknown"]="未读到 DR 设置，接刀前请检查「自动完成动态演练」。",
            ["NoNav"]="请启用 Navex 并允许移动。",
            ["DuplicateNav"]="请只保留一个 Navex。",
            ["NeedBmr"]="当前战斗设置需要 BossModReborn。",
            ["AliasOff"]="使用小队频道前，请关闭 DR「自定义命令别名」。",
            ["AliasCheck"]="未读到 DR 指令别名状态，暂时无法使用小队频道。",
            ["DrAutoQte"]="自动完成动态演练", ["DrLeave"]="自动退出副本",
            ["DrJoin"]="自动任务出发确认", ["DrOpen"]="自动开启宝箱",
            ["DrRepair"]="自动修理", ["DrAlias"]="自定义命令别名",
            ["DrTitle"]="日随工具（DR）", ["DrOff"]="已关", ["DrOn"]="已开",
            ["DrMissing"]="未加载", ["DrUnknown"]="未读到", ["DrDisable"]="请关闭 DR 的",
            ["DrQteHelp"]="接刀位要自动连按，请开启「自动完成动态演练」。",
            ["DrRepairHelp"]="修理只开一处。", ["BmrOptional"]="按需使用", ["NavAuto"]="自动切换寻路",
            ["NoOtherBoss"]="请先关闭原版 BossMod。",
            ["ReadGear"]="已收集", ["IdolsShort"]="可用雕像", ["SpaceShort"]="背包空", ["SlotsShort"]="格",
            ["Apply"]="记住本队接刀人",
            ["Help"]="只打一次不会自动开箱。持续补缺会先检查库存。全员目标达成、背包不足或角色变动时停止。",
            ["Team"]="队伍", ["Status"]="当前进度", ["Settings"]="刷取设置", ["Refresh"]="刷新状态",
            ["Wait"]="正在等待模块启用", ["DefaultPreset"]="BossModReborn 预设（空白自动选择）",
            ["Mark"]="本次选择只对当前角色和队伍生效。可由队长记住整队分工。",
            ["Clear"]="清除本次选择",["Forget"]="忘记整队分工",
                        ["ColTitle"] = "装备收集",
            ["ColNoView"] = "等待当前角色的库存快照",
            ["ColNeed"] = "缺少",
            ["ColUnk"] = "请刷新",
            ["ColBag"] = "背包空位",
            ["ColNotice"] = "库存未查全，请到「仓库」查看。",
            ["ColNote"] = "悬停查看位置。",
            ["ColIdol"] = "大将军的雕像",
            ["ColCard"] = "瓦厉斯幻卡",
            ["ColLearned"] = "已登记",
            ["ColNotLearned"] = "未登记",
            ["ColUnverified"] = "请刷新幻卡",
            ["ColJob"] = "职业",
            ["ColHead"] = "头部",
            ["ColBody"] = "身体",
            ["ColHands"] = "手部",
            ["ColLegs"] = "腿部",
            ["ColFeet"] = "脚部",
            ["ColBox"] = "背包箱子",
            ["ColRoom"] = "兵装空位",
            ["ColTotal"] = "持有",
            ["ColBagCount"] = "背包",
            ["ColNoLocation"] = "暂无位置记录",
            ["ColPartial"] = "请查看「仓库」，打开对应位置后刷新。",
            ["ColItem30137"] = "理想化头部装备箱（品级480）",
            ["ColJob19"] = "骑士",
            ["ColItem30142"] = "理想化的骑爵头链",
            ["ColJob20"] = "武僧",
            ["ColItem30147"] = "理想化的比丘帽",
            ["ColJob21"] = "战士",
            ["ColItem30152"] = "理想化的波伊轻盔",
            ["ColJob22"] = "龙骑士",
            ["ColItem30157"] = "理想化的驭龙战盔",
            ["ColJob23"] = "吟游诗人",
            ["ColItem30162"] = "理想化的诗彩礼帽",
            ["ColJob24"] = "白魔法师",
            ["ColItem30167"] = "理想化的旧医兜帽",
            ["ColJob25"] = "黑魔法师",
            ["ColItem30172"] = "理想化的魔巫阔边帽",
            ["ColJob27"] = "召唤师",
            ["ColItem30177"] = "理想化的召引长角",
            ["ColJob28"] = "学者",
            ["ColItem30182"] = "理想化的古术方帽",
            ["ColJob30"] = "忍者",
            ["ColItem30187"] = "理想化的服部总面",
            ["ColJob31"] = "机工士",
            ["ColItem30197"] = "理想化的枪徒宽边帽",
            ["ColJob32"] = "暗黑骑士",
            ["ColItem30192"] = "理想化的凶恶轻盔",
            ["ColJob33"] = "占星术士",
            ["ColItem30202"] = "理想化的预占包头巾",
            ["ColJob34"] = "武士",
            ["ColItem30207"] = "理想化的春日半颊",
            ["ColJob35"] = "赤魔法师",
            ["ColItem30212"] = "理想化的疾刺船形帽",
            ["ColJob37"] = "绝枪战士",
            ["ColItem30217"] = "理想化的护卫眼罩",
            ["ColJob38"] = "舞者",
            ["ColItem30222"] = "理想化的起舞头饰",
            ["ColItem30138"] = "理想化身体装备箱（品级480）",
            ["ColItem30143"] = "理想化的骑爵青铜胸甲",
            ["ColItem30148"] = "理想化的比丘斗服",
            ["ColItem30153"] = "理想化的波伊束腰衣",
            ["ColItem30158"] = "理想化的驭龙战铠",
            ["ColItem30163"] = "理想化的诗彩背心",
            ["ColItem30168"] = "理想化的旧医长袍",
            ["ColItem30173"] = "理想化的魔巫长袍",
            ["ColItem30178"] = "理想化的召引长袍",
            ["ColItem30183"] = "理想化的古术斗篷",
            ["ColItem30188"] = "理想化的服部锁帷子",
            ["ColItem30198"] = "理想化的枪徒外套",
            ["ColItem30193"] = "理想化的凶恶胸甲",
            ["ColItem30203"] = "理想化的预占长衣",
            ["ColItem30208"] = "理想化的春日羽织",
            ["ColItem30213"] = "理想化的疾刺外袍",
            ["ColItem30218"] = "理想化的护卫长袍",
            ["ColItem30223"] = "理想化的起舞舞衣",
            ["ColItem30139"] = "理想化手臂装备箱（品级480）",
            ["ColItem30144"] = "理想化的骑爵手铠",
            ["ColItem30149"] = "理想化的比丘半指护手",
            ["ColItem30154"] = "理想化的波伊手铠",
            ["ColItem30159"] = "理想化的驭龙手铠",
            ["ColItem30164"] = "理想化的诗彩护臂",
            ["ColItem30169"] = "理想化的旧医护臂",
            ["ColItem30174"] = "理想化的魔巫腕环",
            ["ColItem30179"] = "理想化的召引半指手套",
            ["ColItem30184"] = "理想化的古术手套",
            ["ColItem30189"] = "理想化的服部手甲",
            ["ColItem30199"] = "理想化的枪徒半指护臂",
            ["ColItem30194"] = "理想化的凶恶手铠",
            ["ColItem30204"] = "理想化的预占护臂",
            ["ColItem30209"] = "理想化的春日笼手",
            ["ColItem30214"] = "理想化的疾刺手套",
            ["ColItem30219"] = "理想化的护卫半指护手",
            ["ColItem30224"] = "理想化的起舞护臂",
            ["ColItem30140"] = "理想化腿部装备箱（品级480）",
            ["ColItem30145"] = "理想化的骑爵护膝裤",
            ["ColItem30150"] = "理想化的比丘护膝裤",
            ["ColItem30155"] = "理想化的波伊衬裤",
            ["ColItem30160"] = "理想化的驭龙马裤",
            ["ColItem30165"] = "理想化的诗彩打底裤",
            ["ColItem30170"] = "理想化的旧医短裙",
            ["ColItem30175"] = "理想化的魔巫打底裤",
            ["ColItem30180"] = "理想化的召引垮裤",
            ["ColItem30185"] = "理想化的古术打底裤",
            ["ColItem30190"] = "理想化的服部软裤",
            ["ColItem30200"] = "理想化的枪徒打底裤",
            ["ColItem30195"] = "理想化的凶恶重足铠",
            ["ColItem30205"] = "理想化的预占长裙",
            ["ColItem30210"] = "理想化的春日筒袴",
            ["ColItem30215"] = "理想化的疾刺打底裤",
            ["ColItem30220"] = "理想化的护卫软甲裤",
            ["ColItem30225"] = "理想化的起舞打底裤",
            ["ColItem30141"] = "理想化脚部装备箱（品级480）",
            ["ColItem30146"] = "理想化的骑爵锁甲靴",
            ["ColItem30151"] = "理想化的比丘短靴",
            ["ColItem30156"] = "理想化的波伊筒靴",
            ["ColItem30161"] = "理想化的驭龙高筒靴",
            ["ColItem30166"] = "理想化的诗彩短靴",
            ["ColItem30171"] = "理想化的旧医高筒靴",
            ["ColItem30176"] = "理想化的魔巫短靴",
            ["ColItem30181"] = "理想化的召引尖头靴",
            ["ColItem30186"] = "理想化的古术筒靴",
            ["ColItem30191"] = "理想化的服部缠足",
            ["ColItem30201"] = "理想化的枪徒高筒靴",
            ["ColItem30196"] = "理想化的凶恶锁甲靴",
            ["ColItem30206"] = "理想化的预占凉鞋",
            ["ColItem30211"] = "理想化的春日草履",
            ["ColItem30216"] = "理想化的疾刺高筒靴",
            ["ColItem30221"] = "理想化的护卫高筒靴",
            ["ColItem30226"] = "理想化的起舞舞鞋",
            ["ColItem29993"] = "九宫幻卡：瓦厉斯·耶·加尔乌斯",
            ["ColItem30227"] = "大将军的雕像",

        });
    public override bool HasSettings => true;
    private string L(string key) => OmniLoc.Get(this,key);

#if !BOZJA_HOST_TEST && !BOZJA_CHECKS
    private readonly RequirementPanel requirements = new();
#endif
    private int page,collectionTab,optionsTab;
    private ulong pageOwner;
    private bool chooseJobs;
    private static bool Pill(string label,bool active=false,bool main=false)
    {
        var t=OmniToolbox.UI.Theme.OmniTheme.Tokens;
        Vector4 fg=t.Text, bg=t.Surface;
        var fill=active ? Vector4.Lerp(fg,t.Primary,.12f) : Vector4.Lerp(bg,fg,.075f);
        var ink=active ? bg:fg;
        fill.W=ink.W=1;
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding,ImGui.GetFontSize());
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding,new Vector2(ImGui.GetFontSize()*(main?.94f:.70f),ImGui.GetFontSize()*(main?.40f:.28f)));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize,0f);
        ImGui.PushStyleColor(ImGuiCol.Button,fill);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered,Vector4.Lerp(fill,ink,.1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive,Vector4.Lerp(fill,ink,.16f));
        ImGui.PushStyleColor(ImGuiCol.Text,ink);
        try{return ImGui.Button(label);}
        finally{ImGui.PopStyleColor(4);ImGui.PopStyleVar(3);}
    }
    private static void RowTitle(string title)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(title);
        ImGui.SameLine();
    }
    private static void Note(string text)
    {
        var t=OmniToolbox.UI.Theme.OmniTheme.Tokens;
        OmniControls.TextWrapped(Vector4.Lerp(t.Text,t.Surface,.17f),text);
    }
    public override bool DrawSettings()
    {
        if(session is not { } s){ImGui.TextWrapped(L("Wait"));return false;}
        bool changed=false;
        ulong self=s.Party.Self;
        bool idle=!s.Active;
        s.panel.Draw(self,s.Party.Zone,ImGui.GetFrameCount(),idle);
        bool helper=s.Helping;
        int target=s.JobPrompt?0:config.TargetJobsFor(self);
        void Inline(){ImGui.SameLine();}
        bool Button(string label)=>Pill(label);
        bool Choice(string label,bool selected)=>Pill(label,selected);
        void Number(string label,int value,int min,int max,Action<int> assign)
        {
#if !BOZJA_HOST_TEST && !BOZJA_CHECKS
            ImGui.SetNextItemWidth(Math.Clamp(ImGui.GetContentRegionAvail().X*.30f,108,166));
#endif
            if(ImGui.InputInt(label,ref value)){assign(Math.Clamp(value,min,max));changed=true;}
        }
        void Flag(string label,bool value,Action<bool> assign)
        {
            if(ImGui.Checkbox(label,ref value)){assign(value);changed=true;}
        }
        if(self!=pageOwner){pageOwner=self;page=collectionTab=optionsTab=0;chooseJobs=false;}
        float unit=ImGui.GetFontSize();
        float width=ImGui.GetContentRegionAvail().X;
        bool wide=width>=unit*30;
        bool teamReady=s.Party.HasLeader;
        bool inBattleZone=s.Party.Zone==Territory;
        bool inDuty=inBattleZone || DService.Instance().DutyState.IsDutyStarted;
        bool viaParty=config.ViaParty(self);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        if(!idle)viaParty=s.ChannelActive;
#endif
        void ComputerChoice()
        {
            if(!idle)return;
            RowTitle("队伍");
            if(Choice("同一台电脑",!viaParty) && viaParty && self!=0)
            {config.SetComputer(self,true);viaParty=false;changed=true;}
            Inline();
            if(Choice("不同电脑",viaParty) && !viaParty && self!=0)
            {config.SetComputer(self,false);viaParty=true;changed=true;}
            if(viaParty)Note("使用小队频道 /p 发送“收头弃身余脚”等消息同步进度。");
        }
        void ChooseRole()
        {
            if(teamReady)
            {
                RowTitle("分工");
                if(Choice("接刀",s.Selected==Role.Catch))s.Command("catch");
                Inline();if(Choice("输出",s.Selected==Role.Damage))s.Command("damage");
                if(s.Selected==Role.None)Note("建议坦克接刀。能在拼刀前击杀，任选一人即可。");
            }
            else Note("请先组成 2–8 人小队。");
        }
        void Join(float columns){if(width>unit*columns)Inline();}
        if(Pill("刷取###BzPlay",page==0))page=0;
        Inline();if(Pill("装备###BzGear",page==1))page=1;
        Inline();if(Pill("队伍###BzTeam",page==2))page=2;
        Inline();if(Pill("设置###BzConfig",page==3))page=3;
        if(teamReady && wide)
        {
            Inline();
            Note((s.Names.GetValueOrDefault(self)??"")+"  ·  "+(s.Party.IsLeader?"队长":"队员"));
        }
        ImGui.Spacing();
        var reminder=s.RepairReminder;
        if(s.RepairNotice is {Length:>0} repairNotice)Note(repairNotice);
        if(reminder.Length>0 && Button("已核对上次修理"))s.ConfirmRepairNotice(reminder);
        if(s.CanRecheckRepair && Button("核对修理开关"))s.RecheckRepair();
        if(s.MovementNotice.Length>0)
        {
            Note(s.MovementNotice);
            if(s.CanDismissMovementNotice && Button("已手动恢复，核对 BMR"))s.DismissMovementNotice();
        }
        if(idle && s.ReviewRequired)
        {
            if(inDuty)Note("请在副本外核对上次操作。");
            else
            {
                Note("上次操作还没核对。只查库存，不会再次使用物品。");
                if(Pill(s.VoucherNeedsReview?"核对上次兑换":"核对开箱与换装",true,true))s.Command("review");
                if(s.VoucherCanConfirmNoCharge)
                {
                    Join(34);
                    if(Button("已核实未扣款，重新检查"))s.Command("review unpaid");
                }
            }
            if(page!=0 && s.Message.Length>0)Note(s.Message);
            ImGui.Spacing();
        }
        if(page==0)
        {
            if(idle && !s.ReviewRequired && !inDuty)
            {
                RowTitle("目标");
                if(Choice("收集装备",!helper) && helper)s.Command("worker off");
                Inline();if(Choice("打工",helper) && !helper){chooseJobs=false;s.Command("worker on");}
                if(helper)Note("打工时放弃全部装备箱。");
                else if(self!=0)
                {
                    RowTitle("范围");
                    bool subset=BozjaLoot.Restricted(target);
                    if(Choice("全部职业",!subset && !s.JobPrompt) && (subset || s.JobPrompt || chooseJobs))
                    {chooseJobs=false;s.JobPrompt=false;config.SetTarget(self,0);target=0;changed=true;}
                    Inline();
                    string caption=subset?$"已选 {BitOperations.PopCount((uint)target)} 个职业":"指定职业";
                    if(Choice(caption+"###chooseJobs",subset || s.JobPrompt))
                    {
                        chooseJobs=s.JobPrompt || !chooseJobs;
                        if(!subset && chooseJobs)s.JobPrompt=true;
                    }
                    if(chooseJobs)
                    {
                        int perRow=Math.Clamp((int)(width/(unit*7.6f)),2,6);
                        for(int i=0;i<BozjaLoot.Jobs.Length;i++)
                        {
                            uint job=BozjaLoot.Jobs[i];
                            bool on=target!=0 && (target & (1<<i))!=0;
                            if(i%perRow!=0)Inline();
                            if(!ImGui.Checkbox(L("ColJob"+job)+"##goal"+i,ref on))continue;
                            int mask=on ? target|(1<<i) : target&~(1<<i);
                            s.JobPrompt=mask==0;
                            target=mask==BozjaLoot.AllTargetJobs?0:mask;
                            if(mask!=0){config.SetTarget(self,target);changed=true;}
                            if(mask==BozjaLoot.AllTargetJobs)chooseJobs=false;
                        }
                        if(s.JobPrompt)Note("至少选一个职业。");
                        else if(Button("选好了"))chooseJobs=false;
                    }
                }
                ComputerChoice();
                ChooseRole();
                requirements.Home(this,s.Selected,viaParty,!config.External(self) || !config.Move(self));
                if(!helper && s.panel.Waiting)Note(L("StockPending"));
                else if(!helper && s.panel.Failed)Note(L("StockRetry"));
                else if(!helper && !s.JobPrompt && s.Plan is {} goal && s.View is {} inv &&
                    goal.Owner==self && inv.Character==self && goal.TargetJobsMask==target)
                {
                    int stale=inv.StaleGear(goal.TargetJobsMask), pending=goal.Unknown+stale;
                    string space=pending==0 ? string.Format(L("SuggestSpace"),goal.SuggestedSlots) :
                        string.Format(L("SuggestSpaceKnown"),pending);
                    ImGui.TextWrapped($"{L("ReadGear")} {goal.TargetOwned-stale}/{goal.TargetTotal}    {L("IdolsShort")} {inv.BagCount(BozjaLoot.Idol)?.ToString()??"—"}    {L("SpaceShort")} {inv.BagFree} {L("SlotsShort")}    {space}");
                    if(stale>0)Note($"有 {stale} 件只有旧记录。请到「装备 → 仓库」查看。");
                }
                if(self!=0)
                {
                    RowTitle("战斗");
                    if(Button((config.External(self)?"自行输出":"BMR 输出")+"  ·  "+(config.Move(self)?"内置走位":"BMR 走位")+"###battleSetup"))
                    {page=3;optionsTab=1;}
                    if(!config.Move(self))Note("BMR 走位可能进入电网，建议改用内置走位。");
                }
                if(!helper && !s.JobPrompt)
                {
                    bool autoOpen=config.OpenCoffers;
                    if(OmniControls.CheckboxWithHelp(L("OpenAfterDuty"),ref autoOpen,L("OpenAfterDutyHelp")))
                    {config.OpenCoffers=autoOpen;changed=true;}
                    OmniControls.CheckboxWithHelp(L("SpendIdols"),ref s.RedeemChoice,L("SpendIdolsHelp"));
                }
                if(config.Repairs(self) && s.RepairIssue.Length>0)Note(s.RepairIssue);
                ImGui.Spacing();
                bool ready=teamReady && s.Selected!=Role.None && (helper || !s.JobPrompt) && !s.SettlingMovement && !s.SettlingRepair;
                bool canStart=ready && !s.MovementBlocksStart;
                if(canStart)
                {
                    string via=viaParty?"party ":"";
                    if(Pill(helper?"持续打工":"持续刷取",true,true))s.Command(via+(!helper && s.RedeemChoice?"farm redeem":"farm"));
                    Inline();if(Button("只打一次"))s.Command(via+"once");
                }
                if(ready && !helper && !viaParty && s.RedeemChoice)
                {Join(30);if(Button("只兑换"))s.Command("redeem");}
            }
            else if(idle && !s.ReviewRequired)
            {
                if(!inBattleZone)Note("请在副本外准备。");
                else if(!GameState.IsDutyCompleted)
                {
                    ChooseRole();
                    if(teamReady && s.Selected!=Role.None && !s.MovementBlocksStart && !s.SettlingMovement && !s.SettlingRepair)
                    {
                        if(Pill("接手战斗",true,true))s.Command("resume");
                        Note(viaParty?"只接手战斗，通关后手动分配。":"只接手战斗，通关后可选择分配。");
                    }
                }
                else if(viaParty)Note("通关后临时分配仅限同一台电脑。不同电脑请手动分配。");
                else
                {
                    if(teamReady && !s.SettlingMovement && !s.SettlingRepair && (helper || !s.JobPrompt) && Button("通关后分配"))s.Command("settle");
                    Note("同机队员都需确认。只投本人缺少的部位，打工时全部放弃。");
                }
            }
            else if(!idle)
            {
                if(s.Selected!=Role.None)ImGui.TextUnformatted((helper?"打工":"收集装备")+"  ·  "+(s.Selected==Role.Catch?"接刀":"输出"));
                if(s.Eta.Length>0)ImGui.TextWrapped(s.Eta.Split('\n')[0]);
            }
            string state=s.Message.Split(" · Selected")[0];
            if(state.Length>0 && !state.StartsWith("等待选择") && !state.Contains("持有记录") &&
               state!=s.ExchangeNote && state!="Selected")ImGui.TextWrapped(state);
            if(!helper && s.ExchangeNote.Length>0)Note(s.ExchangeNote);
        }
        if(page==1)
        {
            if(Pill("部位",collectionTab==0))collectionTab=0;
            Inline();if(Pill("仓库",collectionTab==1))collectionTab=1;
            Inline();if(Pill("位置",collectionTab==2))collectionTab=2;
            if(idle && inDuty)Note("出本后可刷新库存、开箱。");
            if(idle && !inDuty && !s.ReviewRequired)
            {
                Join(22);
                if(collectionTab==1 && !helper)
                {
                    if(Button("核对库存"))s.Command("stock");
                }
                else if(Button("刷新装备"))s.Command("scan");
                if(!helper && !s.JobPrompt && !s.ReviewRequired && !s.SettlingMovement && !s.SettlingRepair){Join(29);if(Button("检查并开箱"))s.Command("open");}
            }
            Note("85 件理想化装备都能存入收藏柜，背包快满时可去旅馆收纳。");
            if(idle && s.panel.Waiting)Note(L("StockPending"));
            else if(idle && s.panel.Failed)Note(L("StockRetry"));
            else if(!idle && s.View==null)Note(s.Message);
            else DrawCollection(s.View,s.Plan,collectionTab);
            if(idle && s.View==null && !s.Message.StartsWith("等待选择"))ImGui.TextWrapped(s.Message);
        }
        if(page==2)
        {
            ComputerChoice();
            if(viaParty)
            {
                ImGui.Spacing();
                ImGui.TextUnformatted("小队频道 /p");
                Note(PartyWords.Legend);
                Note("停止时会尝试发送一次「缓」通知队友。");
                Note("收头弃身余脚  ·  头部已入包，身体已放弃，脚部未拿到。");
                if(idle && !inDuty)Note("每人选好分工并开始。刷取时请勿手动发送口令。");
            }
            if(!teamReady)Note("请先组成 2–8 人小队。");
            if(teamReady && viaParty && idle)
                ImGui.TextWrapped(string.Join("　",s.Names.Select(x=>x.Value+(x.Key==s.Party.Leader?" ★":""))));
            else if(s.Board.Length>0)ImGui.TextWrapped(s.Board);
            if(s.Active && s.Eta.Length>0)ImGui.TextWrapped(s.Eta);
            if(teamReady && idle)
            {
                ImGui.Spacing();
                if(!inDuty && !viaParty)Note("每人选好分工并启动，队长自动报名。");
                if(!s.ReviewRequired)ChooseRole();
                if(!viaParty && s.Party.IsLeader)
                {
                    RowTitle("记住接刀人");
                    int n=0;
                    foreach(var (id,name) in s.Names)
                    {
                        if(n++>0 && n%3!=1)Inline();
                        if(!Choice(name+"##catch"+id,config.Catcher==id && config.For(s.Party)!=Role.None))continue;
                        config.Catcher=id;config.TeamLeader=s.Party.Leader;
                        config.Members=s.Names.Select(x=>x.Key).OrderBy(x=>x).ToArray();
                        s.SetLocal(Role.None);
                        changed=true;
                    }
                }
                if(Button("重选分工"))s.Command("clear");
                if(!viaParty && s.Party.IsLeader && config.Catcher!=0)
                {
                    Join(20);
                    if(Button("忘记分工"))
                    {
                        config.Catcher=config.TeamLeader=0;config.Members=[];
                        s.SetLocal(Role.None);
                        changed=true;
                    }
                }
            }
        }
        if(page==3)
        {
            if(Pill("连刷",optionsTab==0))optionsTab=0;
            Inline();if(Pill("战斗",optionsTab==1))optionsTab=1;
            Inline();if(Pill("联动",optionsTab==2))optionsTab=2;
            ImGui.Spacing();
            if(optionsTab!=2 && !idle)Note("停刷后可调整设置。");
            if(optionsTab==0 && idle)
            {
                Number("通关上限（0 不限）",config.Limit,0,999,x=>config.Limit=x);
                Number(L("Reserve"),config.Reserve,0,100,x=>{config.Reserve=x;config.CustomReserve=true;});
                if(config.LegacyReserve)
                {
                    Note("已保留原来的 5 格。新版默认预留 1 格。");
                    if(Button("改为 1 格")){config.Reserve=1;config.CustomReserve=true;changed=true;}
                    Join(16);
                    if(Button("保留 5 格")){config.CustomReserve=true;changed=true;}
                }
                if(self!=0)
                {
                    bool repair=config.Repairs(self);
                    if(OmniControls.CheckboxWithHelp(L("AutoRepairRun"),ref repair,L("AutoRepairHelp")))
                    {(config.SkipRepair??=new())[self]=!repair;changed=true;}
                }
            }
            if(optionsTab==1 && idle && self!=0)
            {
                RowTitle("输出");
                if(Choice("自行输出",config.External(self))){config.SetExternal(self,true);changed=true;}
                Inline();
                if(Choice("BMR 预设",!config.External(self))){config.SetExternal(self,false);changed=true;}
                if(config.External(self))Note("请自己开怪或开启输出插件。首领招架时停手。");
                else
                {
                    string preset=config.Preset??"";
                    ImGui.SetNextItemWidth(Math.Clamp(width*.38f,120,240));
                    if(ImGui.InputText("预设名（留空自动选）",ref preset,96)){config.Preset=preset;changed=true;}
                    if(ImGui.IsItemDeactivatedAfterEdit())changed=true;
                }
                RowTitle("走位");
                if(Choice("内置",config.Move(self))){(config.PlayerMovement??=new())[self]=true;changed=true;}
                Inline();
                if(Choice("BMR AI",!config.Move(self))){(config.PlayerMovement??=new())[self]=false;changed=true;}
                if(!config.Move(self))Note("BMR 走位可能进入电网，建议选内置走位。");
                Flag(L("GuardShock"),config.GuardShock,x=>config.GuardShock=x);
                Join(18);Flag("双圈减伤",config.GuardStack,x=>config.GuardStack=x);
                if(Button("返回刷取"))page=0;
            }
            if(optionsTab==2)
            {
                requirements.Draw(this,s.RepairLine,!config.External(self),!config.Move(self),viaParty);
                Note("自修请准备 8 级暗物质，商人修理会花金币。");
                Note("请关闭其他自动开箱、投点、进退本和跟随功能。");
                ImGui.Spacing();
                bool debug=DebugOutput.Enabled;
                if(ImGui.Checkbox("调试日志",ref debug))DebugOutput.Set(debug);
                if(debug)
                {
                    bool chat=DebugOutput.Chat;Inline();
                    if(ImGui.Checkbox("聊天回显",ref chat))DebugOutput.Chat=chat;
                    ImGui.TextWrapped(s.Heading);
                    ImGui.TextWrapped(s.MotionLine);
                    ImGui.TextWrapped(s.RepairState);
                    ImGui.TextWrapped(s.AuditText);
                    if(Button("记录诊断"))s.Command("diag");
                    Inline();if(Button("查看走位"))s.Command("ai");
                }
            }
        }
        if(s.Active)
        {
            ImGui.Spacing();
            bool same=false;
            if(s.CanLast && !s.LastRun)
            {
                if(Pill("本轮后停",true,true))s.Command("last");
                same=true;
            }
            if(s.LastRun)ImGui.TextWrapped(helper?"放弃装备后退本，停止刷取。":"投点后退本，保留箱子。");
            if(s.CanHelp && !helper)
            {
                if(same)Inline();
                if(Button(s.LastRun?"转为打工，放弃本轮装备":"转为打工"))s.Command("worker on");
                same=true;
            }
            if(same)Inline();
            if(Button("立即停止"))s.Interrupt("面板停止");
        }
        return changed;
    }

    public override bool ResetSettings()
    {
        if (session is { Active:true }) return false;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        if(session is { ReviewRequired:true } or { SettlingMovement:true } or { SettlingRepair:true })return false;
#endif
        session?.SetLocal(Role.None);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        if(session is { } owner){owner.RedeemChoice=true;owner.JobPrompt=false;chooseJobs=false;}
#endif
        if (JsonSerializer.Serialize(config)==JsonSerializer.Serialize(new Settings())) return false;
        config.Role=Role.None;config.Catcher=config.TeamLeader=0;config.Members=[];config.Reserve=1;config.CustomReserve=false;config.Limit=0;
        config.MinIdols=0;config.SameComputer?.Clear();config.OwnMovement=true;config.PlayerMovement?.Clear();config.PlayerRotation?.Clear();config.SkipRepair?.Clear();config.GuardShock=true;config.GuardStack=true;config.Targets?.Clear();
        config.OpenCoffers=true;config.Preset="";
        return true;
    }

#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_PREFLIGHT
    internal sealed record StockWarning(ulong Owner, uint Zone, bool Ready, string Summary, string[] Hints);

    private sealed partial class Session
    {
        internal StockWarning? StockNotice;
        private bool checkingStock;

        // Only the inventory read runs on retry. A new Start click is required even on success.
        private bool StopForStock(InventoryView v,BozjaLoot.Decision plan)
        {
            bool retry=checkingStock;
            checkingStock=false;
            if(!retry && (Helping || !openOnly && mode==Mode.Off ||
                afterRun && (mode==Mode.Once || me.Has(Signal.LastRun))))return false;
            int boxes=0;
            for(int i=0;i<BozjaLoot.Boxes.Length;i++)
            {
                uint id=BozjaLoot.Boxes[i];
                int? all=v.Total(id), bag=v.BagCount(id);
                if(bag is not (0 or 1) || all.HasValue && bag>all ||
                    all==null && plan.Need[i]>0)
                    ++boxes;
            }
            bool idols=(mode==Mode.Farm || retry) && EffectiveKeep>0 &&
                !v.CountComplete(BozjaLoot.Idol) && !(plan.Idols>=EffectiveKeep);
            bool noHost=v.Host.Length==0;
            // Stale positives still protect against duplicates. Once the carried balance
            // covers every proven gap, refresh those positives instead of requesting
            // another duty. A verified new coffer still gets its normal opening first.
            bool finalCheck=retry || mode==Mode.Farm && (plan.Missing==0 ||
                plan.Action is not (BozjaLoot.Step.Open or BozjaLoot.Step.Switch) &&
                Rewards.Cost(plan) is int cost && v.CarriesIdols(cost,EffectiveKeep));
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            finalCheck|=redeemOnly;
#endif
            int stale=finalCheck?v.StaleGear(plan.TargetJobsMask):0;
            if(!noHost && plan.Unknown==0 && boxes==0 && !idols && stale==0 && plan.Action!=BozjaLoot.Step.Unknown)
            {
                if(!retry)return false;
                Go(Stage.Finish,"库存已核对，请重新开始。");
                StockNotice=new(actor,Party.Zone,true,$"已收集 {plan.TargetOwned}/{plan.TargetTotal} 件　背包空 {v.BagFree} 格",
                    ["库存检查完成。请回「刷取」页开始。"]);
                return true;
            }
            var missing=new List<string>(3);
            if(plan.Unknown>0)missing.Add($"装备 {plan.Unknown} 件");
            if(boxes>0)missing.Add($"装备箱 {boxes} 种");
            if(idols)missing.Add("雕像");
            if(stale>0)missing.Add($"旧记录 {stale} 件");
            string summary=noHost?"未读到完整库存":missing.Count==0?"物品数量有变化，请重新检查":
                "数量未查清　"+string.Join("、",missing);
            var hints=new List<string>(5);
            if(noHost)hints.Add("请等背包加载完再试。");
            else StockHints(v,plan,hints);
            if(hints.Count==0)hints.Add("请在「装备 → 仓库」查看记录，打开缺少记录的仓库。");
            Halt("请先核对库存。");
            StockNotice=new(actor,Party.Zone,false,summary,hints.ToArray());
            return true;
        }

        private static void StockHints(InventoryView v,BozjaLoot.Decision plan,List<string> hints)
        {
            string stores=v.RefreshStores(plan.TargetJobsMask);
            if(stores.Length!=0)
            {
                hints.Add($"有记录的装备需复查。请重新打开{stores}。");
                hints.Add("等 Omni 更新采集时间后点「重新检查」。仅重新查询不会更新仓库记录。");
            }
            bool outfit=false, incomplete=false;
            for(uint id=30142;id<=30226;++id)
            {
                if(!BozjaLoot.TargetsGear(plan.TargetJobsMask,id) || v.Total(id)!=null)continue;
                if(v.DresserSetOnly(id))outfit=true;
                else if(v.CountComplete(id) && !v.CountComplete(50573u+(id-30142)/5))incomplete=true;
            }
            if(outfit)hints.Add("投影台只有套装记录，无法判断单件。请核对所选职业的部位记录。");
            if(incomplete)hints.Add("投影台套装查询未完成，请打开投影台后重新检查。");
            if(plan.Unknown>0 || stores.Length==0)
            {
                foreach(var line in v.ScopeRows)
                    if(line.Contains("Omni 暂无记录"))hints.Add(line);
                hints.Add("请在 Omni「物品查询」核对仓库记录。");
            }
        }
    }

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    private void RegisterStockWindow(FeatureLifetime activation)
    {
        var ui=DalamudServices.PluginInterface.UiBuilder;
        void DrawStockWindow()
        {
            if(activation.IsStopping || session is not { StockNotice: { } warning } s ||
                !DalamudServices.ClientState.IsLoggedIn || DalamudServices.PlayerState.ContentId!=warning.Owner)return;
            if(s.Party.Zone!=warning.Zone || s.Helping){s.StockNotice=null;return;}
            bool show=true;
            const ImGuiWindowFlags flags=ImGuiWindowFlags.AlwaysAutoResize|ImGuiWindowFlags.NoSavedSettings|ImGuiWindowFlags.NoCollapse;
            var viewport=ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(viewport.Pos+viewport.Size*.5f,ImGuiCond.Appearing,new Vector2(.5f));
            float unit=ImGui.GetFontSize();
            float width=Math.Min(25*unit,Math.Max(12*unit,viewport.Size.X-4*unit));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding,new Vector2(unit));
            try
            {
                bool draw=ImGui.Begin("库存检查###BozjaStockCheck",ref show,flags);
                try
                {
                    if(draw)
                    {
                        ImGui.Dummy(new Vector2(width,0));
                        ImGui.PushTextWrapPos(ImGui.GetCursorPosX()+width);
                        try
                        {
                            ImGui.TextUnformatted(warning.Summary);
                            ImGui.Spacing();
                            foreach(var row in warning.Hints)ImGui.BulletText(row);
                            ImGui.Spacing();
                            if(!warning.Ready)
                            {
                                ImGui.TextDisabled("未开始刷取。核对后请手动开始。");
                                ImGui.Spacing();
                                if(ImGui.Button("重新检查",new Vector2(unit*7,0)) && s.Command("stock"))show=false;
                                ImGui.SameLine();
                            }
                            if(ImGui.Button("关闭",new Vector2(unit*5,0)) ||
                               ImGui.IsWindowFocused() && ImGui.IsKeyPressed(ImGuiKey.Escape,false))show=false;
                        }
                        finally{ImGui.PopTextWrapPos();}
                    }
                }
                finally{ImGui.End();}
            }
            finally{ImGui.PopStyleVar();}
            if(!show && ReferenceEquals(warning,s.StockNotice))s.StockNotice=null;
        }
        activation.OnStopping(()=>ui.Draw-=DrawStockWindow);
        ui.Draw+=DrawStockWindow;
    }
#endif
#endif

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    // Framework thread only. Owner explicitly opts in, starts a new round and binds peers.
    // A submitted command is not an acknowledgement. Even self must echo from the game's log.
    private sealed class PartyPost : IDisposable
    {
        // Always use the explicit native party command. A command-alias module
        // can rewrite it before the game receives it. Never fall back to plain text.
        internal static bool Route(out string detail)
        {
            detail="无法确认小队频道 /p，已停止同步";
            try
            {
                var pi=DalamudServices.PluginInterface;
                var routes=pi.GetIpcSubscriber<string,bool?>("DailyRoutines.IsModuleEnabled");
                bool dr=pi.InstalledPlugins.Any(x=>x.IsLoaded && x.InternalName=="DailyRoutines");
                if(!routes.HasFunction){if(dr)return false;}
                else
                {
                    var aliases=routes.InvokeFunc("CustomizeCommandAlias");
                    if(aliases==true){detail="请先关闭日随工具的自定义指令别名，再用小队频道 /p";return false;}
                    if(aliases==null && dr)return false;
                }
                detail="";return true;
            }
            catch(Exception){return false;}
        }
        private const int MaxRows = 32768;
        private static readonly System.Text.UTF8Encoding Utf8 = new(false, true);
        private Roster bound;
        private int cursor = -1;
        private uint head, resetHead;
        private bool armed, reading, disposed;
        private readonly record struct Sent(string Text, int Previous, uint Head, long At);
        private readonly List<Sent> outstanding = new(8);
        private static bool Framework => DalamudServices.Framework is { IsInFrameworkUpdateThread:true, IsFrameworkUnloading:false };
        private long lastSent;
        private int epoch;
        private readonly record struct Source(int Index, ulong Sender, short Channel, short World, int Slot);
        private readonly List<Source> pending = new(16);
        private readonly List<(ulong Sender,string Line)> accepted = new(8);

        private bool Invalidate()
        {
            armed = false; bound = default; cursor = -1; head = resetHead = 0; outstanding.Clear();
            unchecked { ++epoch; }
            return false;
        }
        public void Dispose(){disposed=true;Invalidate();}

        // No whitespace, command, payload, suffix, zero-width character or alternate channel.
        private static bool Allowed(string? line)
        {
            if(line is not { Length: >=1 and <=10 })return false;
            foreach(char c in line)if(c is < '\u4e00' or > '\u9fff')return false;
            return line.Length==1 ? PartyWords.Candidate(line) : PartyReceipt.Candidate(line);
        }

        private bool SelfEcho(string line,int index,uint current,long now)
        {
            for(int i=outstanding.Count-1;i>=0;i--)
            {
                var sent=outstanding[i];
                if(now<sent.At || now-sent.At>9000){outstanding.RemoveAt(i);continue;}
                if(sent.Text!=line || index<=sent.Previous || index<sent.Head || current<=sent.Head)continue;
                outstanding.RemoveAt(i);
                return true;
            }
            return false;
        }

        private static bool IsParty(int channel) =>
            channel == (int)Dalamud.Game.Text.XivChatType.Party ||
            channel == (int)Dalamud.Game.Text.XivChatType.CrossParty;

        private static bool Same(Roster left, Roster right) =>
            left.HasLeader && right.HasLeader && left.Leader == right.Leader && left.SameParty(right);
        private bool Current(Roster party) =>
            !disposed && Framework && armed && Same(bound, party) && Same(party, Game.Party());

        internal unsafe bool Reset()
        {
            Invalidate();
            if (reading || disposed) return false;
            try
            {
                if(!Framework)return false;
                var party = Game.Party();
                if (!party.HasLeader || !Route(out _)) return false;
                var log = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureLogModule.Instance();
                if (log == null || log->LocalPlayerContentId != party.Self ||
                    log->MsgSourceArrayLength is < 0 or > MaxRows || log->MsgSourceArrayLength>0 && log->MsgSourceArray == null) return false;
                var source = log->MsgSourceArray;
                int n = log->MsgSourceArrayLength;
                uint start = log->GetCurrentLogIndex();
                if(start>int.MaxValue)return false;
                int max = -1;
                for (int i = 0; i < n; ++i)
                {
                    ref var entry = ref source[i];
                    if ((entry.ContentId != 0 || entry.ChatType != 0) && entry.LogMessageIndex > max) max = entry.LogMessageIndex;
                }
                if (source != log->MsgSourceArray || n != log->MsgSourceArrayLength ||
                    log->LocalPlayerContentId != party.Self || log->GetCurrentLogIndex() != start ||
                    !Same(party, Game.Party())) return false;
                cursor = max; resetHead = head = start; bound = party; armed = true;
                return true;
            }
            catch (Exception) { return Invalidate(); }
        }

        internal unsafe bool Read(Roster party, Action<ulong,string> receive)
        {
            if (reading || receive == null) return Invalidate();
            reading = true;
            try
            {
                if (!Current(party)) return Invalidate();
                var log = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureLogModule.Instance();
                if (log == null || log->LocalPlayerContentId != party.Self) return Invalidate();
                int n = log->MsgSourceArrayLength;
                var source = log->MsgSourceArray;
                if (n is < 0 or > MaxRows || n>0 && source == null) return Invalidate();
                uint now = log->GetCurrentLogIndex();
                if (now < head || now>int.MaxValue) return Invalidate();
                if (now==resetHead) return true;
                int max = -1;
                for (int i = 0; i < n; ++i)
                {
                    ref var x = ref source[i];
                    int index = x.LogMessageIndex;
                    if (index < 0 || (x.ContentId == 0 && x.ChatType == 0)) continue;
                    max = Math.Max(max,index);
                    if (index <= cursor || index < resetHead ||
                        !IsParty(x.ChatType) || x.ContentId == 0 || !party.Contains(x.ContentId)) continue;
                    if (pending.Count >= 64 || index > now) return Invalidate();
                    pending.Add(new(index, x.ContentId, x.ChatType, x.World, i));
                }
                if (max < cursor) return Invalidate();
                pending.Sort(static (a,b) => a.Index.CompareTo(b.Index));
                int previous = cursor;
                foreach (var x in pending)
                {
                    if (x.Index <= previous) return Invalidate();
                    previous = x.Index;
                    // A second source for one row makes the sender ambiguous, even on a different channel.
                    for (int i = 0; i < n; ++i)
                        if (i != x.Slot && source[i].LogMessageIndex == x.Index &&
                            (source[i].ContentId != 0 || source[i].ChatType != 0)) return Invalidate();
                    if (!log->GetLogMessageDetail(x.Index, out _, out byte[] message, out ushort kind, out _, out _, out _) ||
                        source != log->MsgSourceArray || n != log->MsgSourceArrayLength ||
                        kind != x.Channel || !IsParty(kind)) return Invalidate();
                    ref var check = ref source[x.Slot];
                    if (check.LogMessageIndex != x.Index || check.ContentId != x.Sender ||
                        check.ChatType != x.Channel || check.World != x.World) return Invalidate();
                    if (message.Length is <3 or >30 || message.Length%3!=0) continue;
                    string line;
                    try { line = Utf8.GetString(message); }
                    catch (System.Text.DecoderFallbackException) { continue; }
                    if (!Allowed(line))continue;
                    if (x.Sender==party.Self && !SelfEcho(line,x.Index,now,Environment.TickCount64))continue;
                    accepted.Add((x.Sender,line));
                }
                if (source != log->MsgSourceArray || n != log->MsgSourceArrayLength ||
                    log->LocalPlayerContentId != party.Self || log->GetCurrentLogIndex() != now ||
                    !Current(party)) return Invalidate();
                head = now; cursor = max;
                int stamp = epoch;
                foreach (var x in accepted)
                {
                    if (stamp != epoch || !Current(party)) return Invalidate();
                    receive(x.Sender, x.Line);
                }
                return armed && stamp == epoch;
            }
            catch (Exception) { return Invalidate(); }
            finally { pending.Clear(); accepted.Clear(); reading = false; }
        }

        internal bool CanSubmit(Roster party)
        {
            try
            {
                if(!Current(party))return Invalidate();
                return lastSent==0 || Environment.TickCount64-lastSent>=1500;
            }
            catch(Exception){return Invalidate();}
        }

        internal unsafe bool Send(Roster party,string line)
        {
            try
            {
                if(!Allowed(line) || !CanSubmit(party))return false;
                if(!Route(out _) || !Current(party))return Invalidate();
                var log=FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureLogModule.Instance();
                if(log==null || log->LocalPlayerContentId!=party.Self)return Invalidate();
                uint before=log->GetCurrentLogIndex();
                var source=log->MsgSourceArray;
                int n=log->MsgSourceArrayLength;
                if(before<head || before>int.MaxValue || n is <0 or >MaxRows || n>0 && source==null)
                    return Invalidate();
                // Older messages may not yet have been consumed by Read. Do not advance
                // the shared cursor or allow an unsampled pre-existing self message as echo.
                int previous=cursor;
                for(int i=0;i<n;i++)
                    if(source[i].ContentId!=0 || source[i].ChatType!=0)
                        previous=Math.Max(previous,source[i].LogMessageIndex);
                if(source!=log->MsgSourceArray || n!=log->MsgSourceArrayLength ||
                    log->LocalPlayerContentId!=party.Self || before!=log->GetCurrentLogIndex() ||
                    !Current(party))return Invalidate();
                long now=Environment.TickCount64;
                for(int i=outstanding.Count-1;i>=0;i--)
                    if(now-outstanding[i].At>9000 || outstanding[i].Text==line)outstanding.RemoveAt(i);
                if(outstanding.Count>=8)return Invalidate();
                int stamp=epoch;
                lastSent=now;
                OmenTools.OmenService.ChatManager.Instance().SendMessage("/p " + line, false);
                if(stamp!=epoch || !Current(party))return Invalidate();
                outstanding.Add(new(line,previous,before,now));
                return true; // submitted only. SelfEcho is required before acknowledgement.
            }
            catch(Exception){return Invalidate();}
        }
    }
#endif

#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
    // A player chooses a current party and explicitly starts one session. The host
    // command list has no chat mode. We never infer progress by polling a local MMF.
    private sealed partial class Session
    {
        private PartyPost? posts;
        private PartyWords? words;
        private bool fareObserver,channelTrip;
        private Func<bool>? fareBill;
        private long nextFareCheck;
        private readonly Dictionary<ulong,PartyReceipt> reports=new();
        private PartyReceipt? proof,sentProof;
        private long proofAt,nextRead,allowOpen,waitPartySince,lastChannelWrite;
        private string receiptError="";
        private static bool SameChannelRoster(Roster a,Roster b)=>
            a.HasLeader && b.HasLeader && a.Self==b.Self && a.Leader==b.Leader && a.SameParty(b);
        internal bool ChannelActive=>words!=null || withdrawal!=null;
        private bool StartChannel(Roster party)
        {
            if(!PartyPost.Route(out string issue)){Halt(issue);return false;}
            posts??=new PartyPost();
            if(!SameChannelRoster(party,Game.Party()) || !posts.Reset() || !SameChannelRoster(party,Game.Party()))
            {Halt("请核对小队频道和队伍后重新开始");return false;}
            words=new PartyWords(party,mode,Now);
            if(completed>0)words.RepeatAt=35_000;
            proof=sentProof=null;proofAt=nextRead=allowOpen=waitPartySince=0;
            reports.Clear();receiptError="";fareObserver=channelTrip=false;
            return true;
        }
        // Local automation is already cancelled during this terminal step. Leave
        // only the original /p writer for one withdrawal, never a background task.
        private volatile PartyPost? withdrawal;
        private Roster withdrawParty;
        private long withdrawBy;
        private string withdrawalReason="";
        private void StopChannel(bool withdraw=false)
        {
            withdrawal?.Dispose();withdrawal=null;
            if(posts==null && words==null)return;
            if(withdraw && armed && words is { CanWithdraw:true } w &&
               (step is Stage.Ready or Stage.Queue or Stage.Outside || step==Stage.Inspect && channelTrip) &&
               (step!=Stage.Queue || !queued))
            {
                withdrawParty=w.Party;
                withdrawBy=Now+1800;
                withdrawal=posts;posts=null;
            }
            posts?.Dispose();posts=null;words=null;fareObserver=channelTrip=false;fareBill=null;nextFareCheck=0;
            reports.Clear();proof=sentProof=null;receiptError="";Board="";
        }
        private void Withdraw(long now,PartyPost writer)
        {
            bool sent=false,wait=false;
            try
            {
                if(now>withdrawBy || armed || cancelled || step!=Stage.Halt || actor!=withdrawParty.Self ||
                    !InventoryPort.Same(actor))return;
                var p=Game.Party();
                if(!SameChannelRoster(withdrawParty,p) || p.Zone is 0 or Territory || p.Zone!=withdrawParty.Zone)return;
                if(lastChannelWrite!=0 && now-lastChannelWrite<1530){wait=true;return;}
                if(!writer.CanSubmit(p) || !ReferenceEquals(withdrawal,writer) || cancelled)return;
                lastChannelWrite=now;
                sent=writer.Send(p,"缓");
            }
            finally
            {
                if(!wait)
                {
                    writer.Dispose();withdrawal=null;
                    Message=withdrawalReason+(sent?"，已提交小队停止通知，送达待确认":"，小队停止通知未发送，请告知队友");
                }
            }
        }
        private string PartyProgress(PartyWords w)
        {
            string Label(ulong id)
            {
                if(step==Stage.Outside && mode==Mode.Farm)return w.ReturnLabel(id);
                if(w.Reported(id))return "已核对";
                if(w.Present(id))return "可开箱";
                if(id==actor)return RoleName(Selected)+" · "+StageLabel(step);
                if(w.Ready.TryGetValue(id,out var reply))
                    return reply switch{"接"=>"接刀","准"=>"输出","守"=>"接刀协助",_=>"输出协助"};
                return id==bound.Leader && w.Requested?"已召集":"等候确认";
            }
            return string.Join("\n", w.Ids.Select(id=>(Names.GetValueOrDefault(id)??"队员")+
                (id==bound.Leader?" ★":"")+"  ·  "+Label(id)));
        }
        private void ReceiveLine(PartyWords w,ulong sender,string line,long now)
        {
            if(!ReferenceEquals(words,w) || !bound.Contains(sender) || cancelled || !armed)return;
            if(line=="收")return; // standalone chat never proves item delivery
            if(PartyWords.Candidate(line)){w.Receive(sender,line,now);return;}
            if(step is not (Stage.Loot or Stage.Exit) || !confirmedEnd || !w.Open ||
               !PartyReceipt.TryParse(line,out var receipt))return;
            if(sender==actor && receipt!=sentProof)return;
            if(reports.TryGetValue(sender,out var prior) && prior!=receipt)
            {receiptError="同一队员的分配回执有变化，请核对装备箱";return;}
            w.Receive(sender,"收",now);
            if(w.Reported(sender))reports[sender]=receipt;
        }

        private bool Post(PartyWords w,string key,long now,string? text=null)
        {
            if(!armed || cancelled || posts==null || !ReferenceEquals(words,w) ||
                lastChannelWrite!=0 && now-lastChannelWrite<1500 || !w.CanSend(key,now))return false;
            var p=Game.Party();
            if(!w.Matches(p) || !posts.CanSubmit(p) || !w.Reserve(key,now))return false;
            if(posts.Send(p,text??key)){lastChannelWrite=now;return true;}
            Halt("小队频道 /p 发送失败，请核对频道设置");
            return false;
        }

        private void MissingReply(PartyWords w,long now,string why)
        {
            // One bounded veto while still armed, never a background send after stopping.
            Post(w,"缓",now);
            if(armed)Halt(why);
        }

        private bool FinalRelease(PartyWords w,long now,bool ending)
        {
            // Everyone must still be available after reading all of 验 or 妥.
            // A missing final echo can still be vetoed during the quiet period.
            Message=ending?"收尾意向已核对，等候队员反馈":"出本意向已核对，等候队员反馈";
            if(w.ReleaseExpired(now))
            {Halt(ending?"本轮收尾确认已过期，未兑换":"本轮出本确认已过期，已保留装备箱");return false;}
            if(!w.Released)
            {
                if(w.Missing("合",now))MissingReply(w,now,ending?"收尾确认不全，未兑换":"出本确认不全，已保留装备箱");
                else Post(w,"合",now);
                return false;
            }
            return w.ReadyToRelease(now) && PollChannel(now,finalRead:true) && !cancelled;
        }

        // The original cursor remains active until the actual initial teleport
        // request, including the local Omni check and the interval after handoff.
        private bool BindChannelFare(long now,Func<bool> check)
        {
            if(!armed || mode!=Mode.Farm || step!=Stage.Ready || !me.Has(RedemptionVote.Offer) ||
               words is not { MyOffer:true, EndDeferred:false, Failed:false } w || !w.ReadyToRelease(now) ||
               cancelled || Helping || Busy || channelTrip || fareObserver)return false;
            channelTrip=true;fareBill=check;
            return true;
        }
        private bool VerifyChannelFare()=>channelTrip && words is { MyOffer:true } w &&
            w.DepartureWindow(Now) && PollChannel(Now,finalRead:true) && !cancelled;

        private bool FareWitness(long now)
        {
            if(!armed || cancelled || words is not { HasPayers:true, Released:true, EndDeferred:false } w ||
               channelTrip!=w.MyOffer || !channelTrip && !fareObserver || w.DepartureExpired(now))
            {Halt("兑换前在场确认不全或已过期，未出发");return false;}
            if(channelTrip && now>=nextFareCheck)
            {
                nextFareCheck=now+1000;
                if(fareBill?.Invoke()!=true)
                {Halt("本人职业、装备、雕像或兑换授权发生变化，未出发");return false;}
            }
            Message=channelTrip?"准备传送，等待全队确认":"队友准备兑换，正在核对全员在场";
            if(!w.WitnessSent){Post(w,"启",now);return false;}
            return w.DepartureWindow(now) && PollChannel(now,finalRead:true) && !cancelled;
        }
        private void ReleaseChannelFare()
        {
            StopChannel();
            armed=false;mode=Mode.Off;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            ReleaseRepair();
#endif
        }

        private bool PollChannel(long now,bool finalRead=false)
        {
            if(words is not { } w || posts==null)return false;
            // Preserve this round's cursor through the loading screen. Resume on
            // the original roster outside, before anyone may spend a coffer.
            if(step==Stage.Exit && duty?.Leaving==true)return true;
            if(!finalRead && now<nextRead)return waitPartySince==0 || step is Stage.Enter or Stage.Center or Stage.Fight;
            nextRead=now+150;
            var p=Game.Party();
            bool fighting=step is Stage.Enter or Stage.Center or Stage.Fight;
            if(!p.HasLeader || p.Zone==0)
            {
                // Loading screens can briefly have no party. No send or automatic
                // queue, pass or leave is allowed while ownership is uncertain.
                if(waitPartySince==0)waitPartySince=now;
                if(fighting)return true;
                if(now-waitPartySince>15_000)Halt("未读到当前小队，请重新开始");
                return false;
            }
            waitPartySince=0;
            if(!w.Matches(p))
            {
                if(fighting){receiptError="队伍已变更，请手动核对分配";return true;}
                Halt("队员或队长有变化，请重新开始");return false;
            }
            if(receiptError.Length==0)
            {
                w.ObserveDuty(p.Zone==Territory,Game.Combat,now);
                if(!posts.Read(p,(id,line)=>ReceiveLine(w,id,line,now)))receiptError="小队记录中断，请核对队伍";
            }
            if(receiptError.Length!=0 || w.Failed)
            {
                if(fighting)return true;
                Halt(receiptError.Length==0?w.Error:receiptError);return false;
            }
            if((step is Stage.Ready or Stage.Outside || channelTrip) && w.AwaitingRelease &&
               (p.Zone!=w.Party.Zone || !InventoryPort.Ready(actor)))
            {Halt(step==Stage.Ready?"收尾时角色状态有变化，未兑换":"出本时角色状态有变化，已保留装备箱");return false;}
            if(w.Last)me.Flags|=Signal.LastRun;
            if(me.Has(Signal.LastRun) && !w.Last && CanLast)
            {
                Post(w,"停",now);
                if(!armed)return false;
            }
            return true;
        }

        private void ReadyChannel(PartyWords w,Team t,long now)
        {
            var p=Game.Party();
            if(!w.Matches(p) || p.Zone is 0 or Territory || p.Zone!=bound.Zone ||
                InventoryPort.Job==0 || InventoryPort.Job!=View?.Job ||
                Selected is not (Role.Catch or Role.Damage) || !me.Has(Signal.CombatReady) ||
                mode==Mode.Farm && !Helping && !me.Has(Signal.InventoryKnown))
            {Halt("职业、分工、队伍或库存发生变化，请重新开始");return;}
            if(!InventoryPort.Ready(actor)){Message="等待本人就绪";return;}
            bool wants=!Helping && me.Has(Signal.WantsRun) && !me.Has(RedemptionVote.Funded) &&
                !me.Has(RedemptionVote.Offer);
            // Seven spare slots are for a new duty. A finished player or a reviewed
            // buyer may still agree to end. The local bill checks its own space.
            bool endOnly=me.Has(Signal.LowSpace);
            if(endOnly && (mode!=Mode.Farm || wants || !Helping && !me.Has(Signal.GoalsDone) &&
                !me.Has(RedemptionVote.Funded) && !me.Has(RedemptionVote.Offer)))
            {Halt("背包空间不足，未发送准备消息");return;}
            w.SetReady(Selected,wants);
            var result=w.Resolve(now);
            if(result==PartyWords.Plan.Halt){Halt(w.Error);return;}
            if(result==PartyWords.Plan.End)
            {
                // "助/守" also describes a player whose remaining gear is blocked.
                // A leader's "齐" alone never authorizes anyone to travel or buy.
                if(!w.EndConfirmed)
                {
                    Message="等待全队核对收尾意向";
                    string vote=Helping || !RedemptionVote.NeedsCheck(me) ? "妥" : "缓";
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BOZJA_REDEEM_CHECKS
                    if(vote=="妥" && me.Has(RedemptionVote.Offer) && redeemThisRun && !Helping)vote="兑";
#endif
                    if(w.Missing(vote,now))MissingReply(w,now,"收尾确认不全，未兑换");
                    else if(!w.EndEcho)Post(w,vote,now);
                    return;
                }
                if(w.EndDeferred)
                {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                    if(me.Has(RedemptionVote.Funded) && redeemThisRun){Finish(voucherNote);return;}
#endif
                    Finish("仍有目标待核或队员未选择兑换，已停止报名，本次不兑换");return;
                }
                if(!fareObserver && !FinalRelease(w,now,ending:true))return;
                if(w.HasPayers && !w.MyOffer)
                {
                    fareObserver=true;
                    if(!FareWitness(now))return;
                    Finish(Helping?"已完成打工，队友自行核对兑换":"收尾已确认，队友自行核对兑换");
                    return;
                }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                if(me.Has(RedemptionVote.Offer) && redeemThisRun && !Helping)
                {
                    if(!w.MyOffer || RedemptionVote.NeedsCheck(me) || w.Ids.Any(id=>id!=bound.Leader &&
                        (!w.Ready.TryGetValue(id,out var vote) || vote is not ("助" or "守"))))
                    {Halt("队伍目标未确认，本次不兑换");return;}
                    if(!CheckDeparture(out var issue)){Halt(voucherNote=issue+"，未出发");return;}
                    DepartAfterReview(now);
                    return;
                }
#endif
                Finish(Helping?"队伍无需再刷，结束打工":me.Has(RedemptionVote.Funded)?
                    "雕像已够，本次未选择兑换":"全队已无可刷的缺件");
                return;
            }
            if(result==PartyWords.Plan.Queue)
            {
                if(endOnly){Halt("背包空间不足，未确认参加");return;}
                if(w.Last || cancelled || !SameChannelRoster(p,Game.Party()))
                {Halt("本轮已取消，未报名");return;}
                if(me.Round<=0)me.Round=Random.Shared.NextInt64(1,long.MaxValue);
                PrepareDuty(t);me.Flags|=Signal.RotationOn;
                Go(Stage.Queue,p.IsLeader?"全队就绪，准备报名":"已就绪，等待队长报名",110_000);
                Publish(now);return;
            }
            if(p.IsLeader)
            {
                var verdict=w.Outcome(now);
                if(w.Failed){Halt(w.Error);return;}
                if(endOnly && verdict=="行"){Halt("背包空间不足，未报名");return;}
                Message=$"小队频道 /p  ·  就绪 {w.Ready.Count}/{w.Ids.Length}";
                Post(w,verdict.Length==0?w.Ask:verdict,now);
            }
            else
            {
                Message=w.Requested?"等待队长确认":"等待队长在小队频道召集";
                Post(w,w.Expected,now);
            }
        }

        private bool CanCollect(PartyWords w,long now)
        {
            if(mode==Mode.Farm && completed>=limit && !w.CapEcho && !w.Last)
            {
                Message="本轮达到上限，通知队友";
                Post(w,"限",now);return false;
            }
            if(w.Open || !bound.IsLeader && w.Present(actor))return true;
            Message=$"等待全员核对开箱前背包 {w.Opening}/{w.Ids.Length}";
            if(now>=allowOpen && !Game.Combat)Post(w,"开",now);
            return false;
        }

        private void ReportChannel(PartyWords w,DutyPort port,long now)
        {
            if(!boxes.TryPartyReceipt(me,out var mine))
            {Halt("装备箱或背包记录不一致，请手动核对");return;}
            if(sentProof is {} prior && prior!=mine)
            {Halt("装备箱数量有变化，请手动核对后退出");return;}
            if(proof!=mine)
            {
                proof=mine;proofAt=now;lastReady=0;
                Message="确认装备箱入包";return;
            }
            // A roll that has no positive bag delta can still be in transit.
            if(now-proofAt<((mine.Dropped & ~(mine.Gained | mine.Passed))==0 ? 1500 : 3500))return;
            w.Verified(now);
            if(!w.Reported(actor))
            {
                if(Post(w,"收",now,mine.Text))sentProof=mine;
                if(!armed)return;
            }
            if(!w.Collected || reports.Count!=bound.Count || !reports.ContainsKey(actor))
            {Message=$"核对全队分配 {reports.Count}/{bound.Count}";return;}
            if(!PartyReceipt.Agreed(bound,mine,reports,out var skipped,out var why))
            {Halt(why+"，请手动核对");return;}
            if(!port.VerifyNoDemand(skipped)){Halt(port.Reason);return;}
            Message=why;
            if(me.Has(Signal.LastRun) && !w.Last){lastReady=0;return;}
            if(!w.CheckedLoot)
            {
                Message="本人分配已核对，等待队员核对全部回执";
                if(!bound.IsLeader)Post(w,"核",now);
                return;
            }
            if(!w.CanLeave)
            {
                Message="分配已核对，等待队长确认退出";
                if(bound.IsLeader)Post(w,"退",now);
                return;
            }
            if(lastReady==0)lastReady=now;
            if(now-lastReady<1000)return;
            me.Flags|=Signal.ReadyToExit;
            Go(Stage.Exit,"全队已核对分配，正在退出",60_000);Publish(now);
        }
        // A late stop can cross another character's exit request. Keep the old cursor
        // until each player is actually back and has witnessed every player's intent.
        private bool ReturnChannel(PartyWords w,long now)
        {
            if(mode==Mode.Once)return true; // no automatic use or follow-up
            if(!w.Collected || !w.CheckedLoot || !w.CanLeave || !me.Has(Signal.Settled))
            {Halt("本轮退出依据不完整，已保留装备箱");return false;}
            if(!w.AllOutside)
            {
                Message=$"已保留装备箱，等待本轮队员出本 {w.OutsideCount}/{bound.Count}";
                if(!w.Returned)Post(w,me.Has(Signal.LastRun) || w.Last ? "留" :
                    completed>=limit || w.AtCap ? "止" : "回",now);
                return false;
            }
            if(w.Last){me.Flags|=Signal.LastRun;return true;}
            if(!w.OutsideReady)
            {
                Message="等待全员核对出本意向，暂不开箱";
                if(w.Missing("验",now))MissingReply(w,now,"出本回复不全，已保留装备箱");
                else if(!w.OutsideEcho)Post(w,"验",now);
                return false;
            }
            return FinalRelease(w,now,ending:false);
        }
        private bool CheckChannelExit(PartyWords w,DutyPort port,long now)
        {
            if(!w.Collected || !w.CanLeave || !w.Matches(Game.Party()) || !confirmedEnd || !me.Has(Signal.ReadyToExit) ||
                !boxes.TryPartyReceipt(me,out var mine) || mine!=sentProof ||
                reports.Count!=bound.Count || !PartyReceipt.Agreed(bound,mine,reports,out var skip,out _) ||
                !port.VerifyNoDemand(skip))
            {Halt("队伍或装备箱回执有变化，未退本");return false;}
            if(me.Has(Signal.LastRun) && !w.Last)
            {Post(w,"停",now);return false;}
            return true;
        }
    }
#endif

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    // Settings draw contributes only an edge. All reads and resets belong to the framework.
    internal sealed class PanelProbe
    {
        private readonly InventoryProbe probe = new();
        private int lastFrame=-1;
        private ulong lastOwner, pending, scanning;
        private uint lastZone;
        internal volatile bool Readable=false;
        internal bool Failed {get;private set;}
        internal static BozjaLoot.Decision Replan(InventoryView v,int reserve,int mask)
        {
            var plan=BozjaLoot.Plan(v.Character,v.Job,v.Total,v.BagCount,v.CanSwitch,v.BagFree,
                Math.Clamp(reserve,0,100),v.FreeArmory,_=>false,null,mask);
            v.TargetJobsMask=mask;
            return plan;
        }
        internal bool Waiting=>Volatile.Read(ref pending)!=0 || scanning!=0;
        internal void Draw(ulong owner,uint zone,int frame,bool idle)
        {
            if(!Readable)owner=0;
            bool edge=owner!=lastOwner || zone!=lastZone || lastFrame<0 || unchecked((uint)(frame-lastFrame))>1;
            lastOwner=owner;lastFrame=frame;lastZone=zone;
            if(edge && idle && owner!=0 && zone is not (0 or Territory))Volatile.Write(ref pending,owner);
        }
        internal void Cancel()
        {
            Interlocked.Exchange(ref pending,0UL);
            Failed=false;probe.Cancel();scanning=0;
        }
        internal InventoryView? Tick(ulong actor,bool allowed,long now)
        {
            ulong wanted=Interlocked.Exchange(ref pending,0UL);
            if(!Readable || !allowed || !InventoryPort.Same(actor))
            {Cancel();return null;}
            if(scanning!=0 && scanning!=actor)Cancel();
            if(scanning==0)
            {
                if(wanted!=actor)return null;
                scanning=actor;Failed=false;
            }
            if(!probe.Running)probe.Preview(actor);
            probe.Tick();
            if(probe.Running)return null;
            var result=probe.Result;
            Cancel();
            if(!InventoryPort.Same(actor))return null;
            Failed=result==null || result.Character!=actor;
            return Failed?null:result;
        }
    }
    private sealed partial class Session
    {
        internal readonly PanelProbe panel=new();
        // A recovery click can only complete an old stopped operation. It cannot
        // grant a second box use, start a duty, or create a new purchase batch.
        private enum ReviewKind { None, Gear, Purchase, NoCharge }
        private ReviewKind reviewing;
        private uint reviewZone;
        internal bool GearNeedsReview=>!use.Running && (use.Pending || !use.Restored);
        internal bool ReviewRequired=>GearNeedsReview || VoucherNeedsReview;
        // Retain terminal receipts only for the lifetime of this activation.
        // A receipt never transfers an authorization, a retry or another actor's inventory.
        private Dictionary<ulong,(InventoryUse? Gear,RedeemBatch? Bill)> suspended=new();
        internal void ShareReviewsFrom(Session previous)
        {
            suspended=previous.suspended;
            previous.suspended=new();
        }
        internal void ParkReviews()
        {
            if(actor==0)return;
            reviewing=ReviewKind.None;
            scan.Cancel();
            use.DetachForReview();
            voucher?.DetachForReview();
            if(GearNeedsReview || VoucherNeedsReview)
                suspended[actor]=(GearNeedsReview?use:null,VoucherNeedsReview?voucher:null);
            use=new InventoryUse();
            voucher=null;
        }
        private void ResumeReviews()
        {
            if(actor==0 || !suspended.Remove(actor,out var record))return;
            if(record.Gear!=null)use=record.Gear;
            voucher=record.Bill;
            if(ReviewRequired)
                Message="上次操作还需核对，请先检查装备与雕像。";
        }
        private bool ReviewHere()=>!armed && !cancelled && !ReceiptInFlight && !use.Running &&
            !SettlingRepair && !SettlingMovement &&
            !combat.Running && !Round.Active && trip==null && !redeemStarting && !redeemArrived &&
            InventoryPort.Same(actor) && !Game.Combat && !DalamudServices.DutyState.IsDutyStarted &&
            !DalamudServices.ClientState.IsPvP && DalamudServices.ClientState.TerritoryType is not (0 or Territory)
            && GameState.IsTerritoryLoaded;

        private bool RequestReview(string command)
        {
            bool noCharge=command=="review unpaid";
            if(command is not ("scan" or "review" or "review unpaid"))return false;
            if(Active)return true;
            if(!ReviewRequired)
            {
                if(command=="scan")return false;
                Message="没有需要复核的操作。";
                return true;
            }
            if(noCharge && !VoucherCanConfirmNoCharge)
            {Message="请先核对本次兑换的到账和扣款。";return true;}
            if(!ReviewHere())
            {Message="请在副本外等角色和背包就绪，再核对。";return true;}
            panel.Cancel();
            StockNotice=null;
            View=null;
            Plan=null;
            reviewZone=DalamudServices.ClientState.TerritoryType;
            reviewing=noCharge?ReviewKind.NoCharge:VoucherNeedsReview?ReviewKind.Purchase:ReviewKind.Gear;
            scan.Begin(actor);
            Go(Stage.Inspect,"正在核对上次操作，不会自动重试。",65_000);
            return true;
        }

        private void AbortReview()
        {
            reviewing=ReviewKind.None;
            scan.Cancel();
            Go(Stage.Halt,"本次核对已中止，请等角色和背包就绪后重试。");
        }

        private void TickReview()
        {
            bool Valid()=>reviewZone==DalamudServices.ClientState.TerritoryType && ReviewHere() &&
                Now<deadline && reviewing!=ReviewKind.None;
            if(!Valid())
            {
                AbortReview();
                return;
            }
            scan.Tick();
            if(scan.Running)return;
            var kind=reviewing;
            bool valid=Valid();
            reviewing=ReviewKind.None;
            if(!valid || scan.Result is not {} v || v.Character!=actor)
            {
                Go(Stage.Halt,"没有取得本角色的新库存，请再次核对。");
                return;
            }
            v.SessionStartedUtc=stockSince;
            var plan=PanelProbe.Replan(v,config.Reserve,config.TargetJobsFor(actor));
            View=v;
            Plan=plan;
            string note;
            bool settled=kind==ReviewKind.Gear ? use.TryReconcile(v,out note) :
                ReviewVoucher(v,out note,kind==ReviewKind.NoCharge);
            Go(settled?Stage.Finish:Stage.Halt,note);
        }

        private void Preview(bool canRead)
        {
            panel.Readable=canRead && !armed && !Active && !Game.Combat && !DalamudServices.DutyState.IsDutyStarted &&
                !DalamudServices.ClientState.IsPvP && DalamudServices.ClientState.TerritoryType is not (0 or Territory)
                && GameState.IsTerritoryLoaded;
            if(!panel.Readable || !canRead || cancelled || armed || Active || pending!=null ||
                StockNotice!=null || SettlingRepair || ReceiptInFlight || voucher is {Pending:true} ||
                use.Pending || !use.Restored || combat.PendingRelease)
            {
                if(panel.Waiting || panel.Failed)panel.Cancel();
                return;
            }
            if(!panel.Waiting)
            {
                if(View is {} prior && prior.Character==actor && Plan?.TargetJobsMask!=config.TargetJobsFor(actor))
                    Plan=PanelProbe.Replan(prior,config.Reserve,config.TargetJobsFor(actor));
                return;
            }
            var v=panel.Tick(actor,true,Now);
            if(v==null){if(panel.Failed){View=null;Plan=null;}return;}
            v.SessionStartedUtc=stockSince;
            var plan=PanelProbe.Replan(v,config.Reserve,config.TargetJobsFor(actor));
            if(cancelled || pending!=null || !InventoryPort.Same(actor))return;
            View=v;Plan=plan;
            if(DebugOutput.Enabled)Log($"面板库存核对 来源=Omni 持有={plan.Owned} 缺件={v.StrictMissing} 未覆盖={v.StrictUnknown} 时间={v.SnapshotAt} {v.FieldSummary} {v.CoverageDebug()}");
        }
    }
#endif

    private const string Revision = "1.1.0.53";
    private sealed partial class Session(Settings config)
    {
        private readonly long generation = Random.Shared.NextInt64(1,long.MaxValue);
        private long nextSample, deadline, nextPoll, readyAt;
        private ulong actor;
        private ulong helperOwner;
        private DateTimeOffset stockSince=DateTimeOffset.UtcNow;
        internal bool JobPrompt { get; set; }
        private int EffectiveKeep=>config.MinIdols;
        internal bool Helping=>actor!=0 && actor==helperOwner;
        internal bool CanHelp=>!Active || armed && step is Stage.Queue or Stage.Enter or Stage.Center or Stage.Fight;
        internal bool CanLast=>armed && step is Stage.Queue or Stage.Enter or Stage.Center or Stage.Fight or Stage.Won or Stage.Loot or Stage.Exit;
        internal bool LastRun=>me.Has(Signal.LastRun);
        private long groundAt;
        private bool dismountSent;
        private Vector3 groundPosition;
        private Roster groundParty;
        private Roster bound;
        internal Roster Party { get; private set; }
        internal Dictionary<ulong,string> Names { get; private set; } = new();
        internal Role Selected { get; private set; }
        private Choice local;
        private Mode mode;
        private Stage step;
        private Team? team;
        private Signal me;
        private sealed record Request(string Command, ulong Character, long Queued)
        {
            internal Roster ForParty {get;init;}
            internal long KeepRound {get;init;}
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            internal uint? ReviewZone {get;init;}
#endif
        }
        private Request? pending;
        private volatile bool cancelled;
        internal readonly Round Round = new(new Game());
        private readonly CombatController combat = new();
        private readonly InventoryProbe scan = new();
        private InventoryUse use = new();
        private DutyPort? duty;
        internal InventoryView? View { get; private set; }
        internal BozjaLoot.Decision? Plan { get; private set; }
        internal string Message { get; private set; } = "等待选择职责";
        internal string Board { get; private set; } = "";
        internal string Heading { get; private set; } = "读取队伍";
        internal bool Active => Busy || step is not (Stage.Off or Stage.Finish or Stage.Halt);
        private bool Busy => use.Running || scan.Running || jobDeadline!=0 || groundAt!=0
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            || withdrawal!=null
#endif
            ;
        private bool observedOnly, openOnly, armed;
        private int limit, reserve;
        private long jobDeadline;
        private uint jobTarget;
        private int setTarget;
        private string setSignature = "";
        private static long Now => Environment.TickCount64;
        private static string RoleName(Role role) => role switch { Role.Catch=>"接刀", Role.Damage=>"输出", _=>"未选" };
        private static string NameOf(ulong id) => Game.PartyMember(id)?.Name??"待确认";
        internal void SetLocal(Role role) { if (!Active) local=new(role,Party); }

#if !BOZJA_CHECKS
        private unsafe void EnsureGrit()
        {
            uint job=InventoryPort.Job;
            var (stance,action,name)=OpeningStance(Selected,job);
            if (cancelled || action==0 || job!=jobAtStart ||
                !InventoryPort.Same(actor) ||
                GameState.ContentFinderCondition!=DutyPort.FinderId || GameState.IsDutyCompleted ||
                DalamudServices.ObjectTable.LocalPlayer is not { } player || !player.IsValid()) return;
            if (player.StatusList.HasStatus(stance)) { Log($"开场已确认{name} {stance}"); return; }
            var am=BzGame.ActionManager.Instance();
            const BzGame.ActionType type=BzGame.ActionType.Action;
            if(am!=null && am->GetAdjustedActionId(action)==action &&
                am->GetActionStatus(type,action,player.GameObjectID)==0 && !cancelled &&
                am->GetAdjustedActionId(action)==action && !player.StatusList.HasStatus(stance))
                Log($"开场{name}请求={am->UseAction(type,action,player.GameObjectID)}");
            else Log($"开场{name}尚不可用");
        }
#endif
        private void Log(string detail, bool chat=false)
        {
            var line=$"[BozjaDuo {Revision}] {detail}";
            DebugOutput.Info(line);
            if(chat) DebugOutput.Print(line);
        }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        private FarmTiming timing=new();
        private long etaAt;
        private string eta="";
        internal string Eta
        {
            get => Now-etaAt is >=0 and <3500 ? eta : "";
            private set { eta=value;etaAt=Now; }
        }
#endif
        private void Go(Stage s, string msg, int timeout=0)
        {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(s is Stage.Off or Stage.Finish or Stage.Halt)chosenMovement=null;
            if(s is Stage.Off or Stage.Finish or Stage.Halt or Stage.Inspect or Stage.Outside)Eta="";
            if(mode==Mode.Farm && s==Stage.Queue)
            {
                timing.Queue(me.Round,me.LastSettled,Now);
                Log($"连刷计时 样本={timing.Samples} 平均毫秒={timing.Mean}");
            }
            if(mode==Mode.Farm && s==Stage.Outside && me.Has(Signal.Settled))
                timing.Settled(me.Round,boxes.DropCounts);
#endif
            step=s; me.Step=s; Message=msg; deadline=timeout>0?Now+timeout:0;
            readyAt=0;
            Log($"phase={s} run={me.Sequence} role={Selected} job={InventoryPort.Job} {msg}");
        }

        internal bool Command(string raw)
        {
            var submitted=raw.Trim().ToLowerInvariant();
            var cmd=StandardFarm(submitted);
            if(cmd=="stop"){ Interrupt("停止指令"); return true; }
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(withdrawal!=null)return false;
#endif
            if(cmd is not ("debug on" or "debug off" or "status" or "worker on" or "worker off" or "last" or "scan" or "catch" or "damage" or "clear" or "once" or "farm" or "open" or
                "job 19" or "job 21" or "job 22" or "job 25" or "job 31" or "job 32" or "leave reset" or "ai" or "resume" or "settle" or "dismount" or "diag" or "farm redeem" or "stock" or "review" or "review unpaid" or "party once" or "party farm" or "party farm redeem"))return false;
            var owner=Volatile.Read(ref actor);
            if(owner==0 || cancelled)return false;
            bool keep=cmd=="last" && armed && step==Stage.Exit && me.Has(Signal.ReadyToExit);
            return Interlocked.CompareExchange(ref pending,new Request(submitted,owner,Now)
            {
                ForParty=keep?bound:submitted=="settle" || submitted.StartsWith("party ",StringComparison.Ordinal)?Party:default,
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                ReviewZone=cmd is "scan" or "review" or "review unpaid" ? Party.Zone : null,
#endif
                KeepRound=keep?me.Round:0
            },null)==null;
        }
        private static string StandardFarm(string cmd)=>cmd switch
        {
            "redeem"=>"farm redeem",
            "stock"=>"scan",
            "party once"=>"once", "party farm"=>"farm", "party farm redeem"=>"farm redeem",
            _=>cmd
        };
        internal bool Interrupt()=>Interrupt("");
        private volatile string stopSource="";
        internal bool Interrupt(string source)
        {
            if(!cancelled)stopSource=source;
            bool was=Active || Round.Active || combat.Running;
            cancelled=true;
            Interlocked.Exchange(ref pending,null);
            duty?.StopWatching();
            Round.RequestCancel();
            combat.RequestCancel();
            return was;
        }

        private void Describe(bool diag)
        {
            var job=InventoryPort.Job;
            var player=DalamudServices.PlayerState;
            var members=string.Join(" ",Names.Select(x=>x.Value+(x.Key==Party.Leader?"★":"")));
            Log($"{player.CharacterName} 职业={job} 套装={InventoryPort.Set} 职责={RoleName(Selected)} " + 
                $"实队={Party.Count} {members} 互认={team?.Fresh??0} {step}/{Round.State} {Message}",true);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(Eta.Length!=0)Log("全队进度 "+Eta.Replace("\n"," / "),true);
            Log(MotionLine,true);
            if(diag)Log(RepairLine+" "+RepairIssue+" "+RepairState);
            if(diag)Log("收集核查 "+AuditText.Replace("\n"," / "),true);
#endif
            if(diag)
            {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                if(!Active){combat.ExternalRotation=ExternalRotation;combat.OutputOnly=ConfiguredMovement;}
                if(DebugOutput.Enabled && !Active && Party.Zone!=Territory)Log(CrystariumQuote.Describe(actor,true));
                bool ok=combat.Probe(config.Preset??"",out var reason,readOnly:true);
#else
                bool ok=combat.Probe(config.Preset??"",out var reason);
#endif
    #if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                if(ExternalRotation)Log($"pid={Environment.ProcessId} mvid={typeof(BozjaDuo).Module.ModuleVersionId} {Game.PartyDiagnostic()} 自行输出 · 未接管输出预设 本机就绪={ok} {reason}",true);
                else
#endif
                Log($"pid={Environment.ProcessId} mvid={typeof(BozjaDuo).Module.ModuleVersionId} {Game.PartyDiagnostic()} BMR={ok} preset={combat.VerifiedPreset ?? "无"} {reason}",true);
                Log(InventoryPort.DescribeReady(actor),true);
                DescribeSets();
                if (View is { } seen && Plan is { } plan) ExplainBlockedGear(seen, plan);
            }
        }
        // Use the same snapshot and priority as Loot.Plan. Do not mix the team's
        // estimate with this character's local weapon and shelf checks.
        private void ExplainBlockedGear(InventoryView v, BozjaLoot.Decision plan)
        {
            if (v.Character != actor || plan.Owner != actor || v.Host.Length == 0) return;
            int usable = plan.Eligible.Sum(x => (int)x);
            var lines = new List<string>();
            int accounted = 0;
            foreach (uint j in BozjaLoot.Jobs)
            {
                if(!BozjaLoot.TargetsJob(plan.TargetJobsMask,j))continue;
                var missing = BozjaLoot.Boxes.Select(b => BozjaLoot.Gear(b,j))
                    .Where(id => v.DisplayCount(id) == 0).ToArray();
                if (missing.Length == 0) continue;
                bool canSwitch = v.CanSwitch(j);
                var held = canSwitch ? missing.Where(id => v.FreeArmory(id) <= 0).ToArray() : missing;
                if (held.Length == 0) continue;
                accounted += held.Length;
                string why = canSwitch ? "对应部位兵装库空位不足或待核" :
                    !v.GearSignatures.ContainsKey(v.Set) ? "原套装未能确认 "+v.OriginIssue :
                    v.WeaponIssues.GetValueOrDefault(j, "主手或灵魂水晶待核");
                lines.Add($"职业 {j} 缺件 {string.Join(",",held)} · {why}");
            }
            Log($"本角色 {v.SnapshotAt} 职业={v.Job} 缺件={plan.Missing} 可刷={usable} 暂不可刷={plan.Missing-usable} 逐项核对={accounted} 待核={plan.Unknown}");
            foreach (string line in lines) Log("开箱条件 "+line);
        }

        private unsafe void DescribeSets()
        {
            var mgr=BzSets.Instance();
            if (mgr==null)return;
            var list=new List<string>();
            for(int i=0;i<100;i++)
            {
                if(!mgr->IsValidGearset(i))continue;
                var gear=mgr->GetGearset(i);
                if(gear==null || (gear->Flags & BzSets.GearsetFlag.Exists)==0 ||
                   Array.IndexOf(BozjaLoot.Jobs,(uint)gear->ClassJob)<0)continue;
                bool valid=InventoryPort.Signature(i,gear->ClassJob,false,out var issue).Length>0;
                list.Add($"套装 {i+1}（职业编号 {gear->ClassJob}）{(valid?"保存有效":issue)}");
            }
            if(list.Count==0)Log("未找到适用的理想化装备套装",true);
            foreach(var group in list.Chunk(5))Log(string.Join(" / ",group),true);
            if (InventoryPort.Signature(InventoryPort.Set,InventoryPort.Job,true,out var mismatch).Length==0)
                Log($"当前套装穿戴不符（保存/实装） {mismatch}",true);
            else Log("当前套装穿戴一致",true);
        }
        private unsafe void ChangeJob(uint target)
        {
            if(target==InventoryPort.Job){Describe(false);return;}
            if(!InventoryPort.Ready(actor)) {Log(InventoryPort.DescribeReady(actor)+"，未切换套装",true);return;}
            var mgr=BzSets.Instance();
            if(mgr==null)return;
            for(int i=0;i<100;i++)
            {
                if(!mgr->IsValidGearset(i))continue;
                var sig=InventoryPort.Signature(i,target,false);
                if(sig.Length==0) continue;
                setTarget=i;jobTarget=target;setSignature=sig;jobDeadline=Now+12_000;
                View=null; Plan=null;
                if(!InventoryPort.Equip(i)) Message="已尝试换装，等待回读";
                else Message="等待装备生效";
                Log(Message+" job="+target+" slot="+i);
                return;
            }
            Log("未找到完整、无关联投影板的目标套装",true);
        }
        private void UpdateJob()
        {
            if(InventoryPort.Job==jobTarget && InventoryPort.Set==setTarget &&
                InventoryPort.Signature(setTarget,jobTarget,true)==setSignature)
            {
                jobDeadline=0;Message="职业与套装已核对";Describe(false);
            }
            else if(Now>=jobDeadline){jobDeadline=0;Halt("换装状态未确认，请检查装备");}
        }

        private void RefreshParty(Roster p)
        {
            Party=p;
            if(!p.HasLeader || team!=null && (!team.Party.SameParty(p) || team.Party.Leader!=p.Leader))
            {
                team?.Dispose();team=null;Board="";
            }
            if(team==null && p.HasLeader)team=new Team(p,Revision);
            var names=new Dictionary<ulong,string>();
            for(int i=0;i<p.Count && p.Valid;i++) names.Add(p[i],NameOf(p[i]));
            Names=names;
            if(!armed)
            {
                var role=config.For(p);
                if(team is {Complete:true} t && !p.IsLeader && p.Contains(t.Leader.Assigned))
                    role=t.Leader.Assigned==p.Self?Role.Catch:Role.Damage;
                var scoped=local.Resolve(p);
                if(scoped==Role.None)local=default;
                Selected=scoped!=Role.None?scoped:role;
            }
            Heading=$"{NameOf(p.Self)}  ·  {RoleName(Selected)}  ·  {(p.HasLeader?p.IsLeader?"队长":"队员":"队伍未确认")}  ·  {Revision}";
        }

        private void Publish(long now)
        {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            Eta="";
#endif
            if(team==null)return;
            me.Self=actor;me.Leader=team.Party.Leader;me.Generation=generation;
            me.Role=Selected;me.Step=step;me.Mode=mode;
            me.Job=InventoryPort.Job; me.Zone=DalamudServices.ClientState.TerritoryType;
            // Only a current, usable job can confirm the queued application.
            if(step==Stage.Queue && !UsingChannel && (me.Job!=jobAtStart || !InventoryPort.Ready(actor)))me.Job=0;
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            // Never stamp a fresh MMF acknowledgement for a stale inventory vote.
            if(step==Stage.Queue && !UsingChannel && !queued && me.Job!=0 && me.Zone!=Territory &&
               (bound.IsLeader || !team.Leader.Has(Signal.QueueSent)) && !RefreshSignupDemand(out var shortage))
            {
                if(shortage!=null){Halt(shortage);return;}
                me.Job=0;
            }
#endif
            me.Assigned=team.Party.IsLeader && config.For(team.Party)!=Role.None?config.Catcher:0;
            if(Helping)me.Flags|=Signal.Helper;else me.Flags&=~Signal.Helper;
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(words!=null)
            {
                Board=PartyProgress(words);
                return;
            }
#endif
            if(CanLast && me.Round>0 && team.Rows.Any(p=>p.Current(now) && p.Round==me.Round &&
                p.Sequence==me.Sequence && p.Leader==me.Leader && p.Mode==mode && p.Has(Signal.LastRun)))
                me.Flags|=Signal.LastRun;
            if(!team.Publish(me,now)){ Board="等待最新队伍状态";return; }
            if(armed && step is (Stage.Inspect or Stage.Ready) && team.PreparationStopped)
            {Halt("有队员在本次准备期间停止，未报名");return;}
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(mode==Mode.Farm)
                Eta=timing.Display(team.Rows,now,me.Round,me.Sequence);
#endif
            Board=string.Join("\n",team.Ids.Select((id,i) =>
            {
                var item=team.Rows[i];
                var label=Names.GetValueOrDefault(id)??"队员";
                return item.Self==0?$"{label}  ·  未连接":
                    $"{label}{(id==team.Party.Leader?" ★":"")}  ·  {RoleName(item.Role)}  ·  {StageLabel(item.Step)}"+ 
                    (item.Has(Signal.Helper)?"  ·  打工":item.Has(Signal.GoalsPending) && item.Missing>0?"  ·  暂协助":"")+(item.Has(Signal.LastRun)?"  ·  本轮结束":"")+
                    (item.Has(Signal.InventoryKnown)?$"  ·  缺 {item.Missing}  ·  背包空 {item.Free} 格":"")+
                    item.IdolLabel();
            }));
        }
        private static string StageLabel(Stage s)=>s switch
        {
            Stage.Inspect=>"检查中", Stage.Ready=>"就绪", Stage.Queue=>"等待入场", Stage.Enter=>"正在入场",
            Stage.Center=>"场中就位",Stage.Fight=>"战斗中",Stage.Won=>"已通关",Stage.Loot=>"分配中",
            Stage.Exit=>"退出中",Stage.Outside=>"核对所得",Stage.Finish=>"已完成",Stage.Halt=>"已停止",_=>"待机"
        };

#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
        // A live item can invalidate a previous request. It cannot certify the
        // collection, authorize opening a coffer, or introduce a new request.
        private bool RefreshSignupDemand(out string? shortage)
        {
            shortage=null;
            // Every participant needs reward space, including helpers and single
            // runs. Reuse this same live read for the separate collector checks.
            var live=new InventoryView(actor);
            try{InventoryPort.Read(live,countsOnly:true);}
            catch(InvalidOperationException){return false;}
            me.Free=live.BagFree;
            int space=FarmTiming.NextSpace(live.BagFree,reserve);
            if(space<0)
            {
                me.Flags|=Signal.LowSpace;
                shortage=$"报名时背包空 {me.Free} 格，需 {reserve+FarmTiming.RewardSlots} 格，请再腾 {-space} 格后重新开始";
                return false;
            }
            if(mode!=Mode.Farm || Helping || !me.Has(Signal.WantsRun) ||
                me.Has(RedemptionVote.Offer) || me.Has(RedemptionVote.Funded))return true;
            if(View is not {} v || Plan is not {} plan || v.Character!=actor || plan.Owner!=actor ||
               v.TargetJobsMask!=config.TargetJobsFor(actor) || v.TargetJobsMask!=plan.TargetJobsMask)return false;
            if(live.Job!=v.Job || live.Set!=v.Set)return false;

            Span<int> acquired=stackalloc int[5];
            acquired.Clear();
            int wanted=me.WantedBoxes;
            foreach(var (id,count) in live.Live)
            {
                if(count<=0)continue;
                if(id is >=30137 and <=30141){me.Held|=1<<(int)(id-30137);continue;}
                if(!BozjaLoot.TargetsGear(v.TargetJobsMask,id))continue;
                int slot=(int)((id-30142)%5);
                if((wanted&(1<<slot))!=0 && v.DisplayCount(id)==0 &&
                   v.CanSwitch(BozjaLoot.Jobs[(id-30142)/5]) && v.FreeArmory(id)>0)++acquired[slot];
            }
            for(int i=0;i<acquired.Length;i++)
                if(acquired[i]>0 && acquired[i]>=plan.Eligible[i])me.Need&=~(1<<(8+i));

            // A remaining eligible job can still use this type of coffer. A
            // separately confirmed idol deficit can also justify another run.
            if(me.WantedBoxes!=0 || me.Keep>0 && plan.Idols is int n && n<me.Keep &&
               (v.ObservedScope || v.CountComplete(BozjaLoot.Idol)) &&
               live.Bag.GetValueOrDefault(BozjaLoot.Idol)<me.Keep)return true;
            me.Flags=(me.Flags&~Signal.WantsRun)|Signal.GoalsPending;
            return true;
        }
#endif

        private void Dispatch(string cmd)
        {
            var submitted=cmd;
            cmd=StandardFarm(submitted);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(cmd=="debug on"){DebugOutput.Set(true);Describe(true);return;}
            if(cmd=="debug off"){Log("调试关闭");DebugOutput.Set(false);return;}
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(cmd=="ai"){AiReport();return;}
#endif
            if (cmd is "status" or "diag")
            {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                if(cmd=="status" && !Active && !ReviewRequired)
                    Message=$"{RoleName(Selected)} · {(Helping?"打工":"收集装备")} · {(Party.HasLeader ? Party.IsLeader?"队长":"队员":"未组队")}";
#endif
                Describe(cmd=="diag");return;
            }
            if(cmd=="last")
            {
                if(!CanLast){Log("请在本轮报名至分配结束期间选择停刷",true);return;}
                me.Flags|=Signal.LastRun;
                Publish(Now);Log("打完这次就结束，照常分配并退出，保留装备箱",true);return;
            }
            if(cmd is "worker on" or "worker off")
            {
                if(!CanHelp || Active && cmd=="worker off"){Log("通关后分配方案已锁定，或正在刷取，不能在此时恢复需求",true);return;}
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
                if(cmd=="worker on" && !Helping && mode==Mode.Farm && step==Stage.Queue &&
                    words!=null && !queued && (bound.IsLeader || duty is { AwaitingRegistration:true }) &&
                    me.Has(Signal.WantsRun) &&
                    !me.Has(RedemptionVote.Offer) && !me.Has(RedemptionVote.Funded))
                {
                    helperOwner=actor;
                    Halt("本角色已转为打工，原刷取需求作废，请全队重新准备");
                    return;
                }
#endif
                helperOwner=cmd=="worker on"?actor:0;
                Publish(Now);Log(Helping?"本角色打工，放弃追忆战的所有装备箱":"本角色按缺件投点",true);return;
            }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(RequestReview(cmd))return;
            if(ReceiptInFlight || voucher is { Pending:true }){Message="请先核对上一笔兑换，未重新提交";return;}
            if(SettlingRepair){Message="上次自动修理正在收尾，请稍后启动";return;}
#endif
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
            if(SettlingMovement || submitted!="redeem" && cmd is ("resume" or "once" or "farm" or "farm redeem") &&
                !MovementReady()){Message=MovementNotice;return;}
#endif
            if(Active || combat.PendingRelease || use.Pending || !use.Restored)
            { Log("仍有任务或操作待核对",true);return; }
            RefreshParty(Game.Party());
            if(cmd is "catch" or "damage" or "clear")
            {
                if(cmd!="clear" && !Party.HasLeader){Log("请先组队并确认队长，再指定本轮职责",true);return;}
                SetLocal(cmd=="catch"?Role.Catch:cmd=="damage"?Role.Damage:Role.None);
                RefreshParty(Party);Publish(Now);Describe(false);return;
            }
            if(cmd is "job 19" or "job 21" or "job 22" or "job 25" or "job 31" or "job 32")
            {ChangeJob(uint.Parse(cmd.AsSpan(4),System.Globalization.CultureInfo.InvariantCulture));return;}
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(cmd=="leave reset")
            {
                Log(DutyPort.LeaveReset(actor)?"已申请退出重置后的追忆战":"未确认首领重置、角色空闲，未退出",true);
                return;
            }
#endif
#if !BOZJA_CHECKS
            if(cmd=="resume"){ResumeLocal();return;}
#if !BOZJA_HOST_TEST
            if(cmd=="settle"){BeginSettle();return;}
#endif
            localRun=false;
#endif
            if(cmd=="dismount")
            {
                if(!Party.HasLeader || !InventoryPort.GroundSample(actor,out groundPosition))
                {Log("请确认已组队、坐骑已落地且静止，未执行下坐骑",true);return;}
                groundParty=Party;groundAt=Now;dismountSent=false;
                Log(Message="正在核对坐骑和落地点",true);return;
            }
            if(Helping && cmd=="open")
            {Message="打工时不开装备箱。请先切回收集装备。";return;}
            if(!Helping && JobPrompt && cmd is ("once" or "farm" or "farm redeem" or "open"))
            {Message="请先选好要收集的职业。";return;}
            if(Party.Zone==Territory || DService.Instance().DutyState.IsDutyStarted)
            { Log(Message="请在副本外准备",true);return; }
            observedOnly=false;
            openOnly=cmd=="open";
            manualBatch=null;batchHost=null;openingOrigin=null;beforeDuty=null;newlyReceived.Clear();
            limit=config.Limit<=0 ? int.MaxValue : Math.Clamp(config.Limit,1,999);reserve=Math.Clamp(config.Reserve,0,100);
            mode=cmd=="once"?Mode.Once:cmd is "farm" or "farm redeem"?Mode.Farm:Mode.Off;
            armed=mode!=Mode.Off;
#if !BOZJA_HOST_TEST && !BOZJA_CHECKS
            redeemOnly=submitted=="redeem";
            if(redeemOnly)
            {
                if(Helping || Party.Zone!=179){Halt("仅兑换需要本人处于旅馆并选择收集装备");return;}
            }
            ConfigureVouchers(cmd);
            chosenMovement=armed ? ConfiguredMovement : null;
#endif
            if(armed && (team==null || Selected==Role.None || !Party.HasLeader))
            {Halt("请先确认队伍并选择职责");return;}
            bound=Party;
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_PREFLIGHT
            StockNotice=null;
            checkingStock=submitted=="stock";
#endif
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(submitted.StartsWith("party ",StringComparison.Ordinal))
            {
                if(!armed || !StartChannel(Party))return;
            }
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            timing=new();Eta="";
#endif
            settledEpochs=epochs=[]; afterRun=false; confirmedEnd=false; queued=false; completed=0; pulls=0; noPeerSince=lastReady=0; lastReported=false;pendingStart=null;
            Round.Leave();
            me=new Signal{Sequence=1,Round=Party.IsLeader?Random.Shared.NextInt64(1,long.MaxValue):0};
            BeginScan();
            // A stop can arrive before the first periodic sample or the leader's round echo.
            if(armed && !UsingChannel)
            {
                team!.BeginPreparation();
                Publish(Now);
            }
        }

        #if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        private bool redeemOnly;
        // A stopping condition only. A cached total, an unopened box or a teammate's
        // surplus is not proof that this character can cover the remaining equipment.
        private bool FullyFunded(InventoryView v,Rewards.Result reward,int missing)
        {
            if(missing<=0 || v.TargetJobsMask!=config.TargetJobsFor(actor) || reward.ExchangeCost is not int price || price<=0 ||
               !v.GoalsVerified(EffectiveKeep) || v.Character!=actor ||
               !v.CarriesIdols(price,EffectiveKeep))return false;
            int absent=0,cost=0;
            for(uint id=30142;id<=30226;id++)
            {
                if(!BozjaLoot.TargetsGear(v.TargetJobsMask,id) || v.VerifiedOwned(id))continue;
                if(!v.ProvenAbsent(id))return false;
                cost+=IdolShop.Cost(id);
                ++absent;
            }
            return absent==missing && cost==price;
        }

#endif
        private void BeginScan(bool afterSettlement=false,bool afterOpening=false)
        {
            var source=View;
            // A lookup hint never authorizes action. Even on a full fallback Plan
            // rechecks owner, current job and every mask before selecting a box.
            preplanned=afterSettlement && afterRun && source!=null && batchHost==source.Host
                ?source.Prepared:null;
            View=null;Plan=null;
            Go(Stage.Inspect,"正在读取 Omni 库存和背包",75_000);
            if(afterOpening)
            {
                if(source==null || batchHost!=source.Host || openingOrigin!=(source.Job,source.Set) ||
                    !use.VerifyRestored(scan,actor,source,observedOnly))
                    Halt("开箱批次、角色或许可已变化，停止后续操作");
                return;
            }
            if(afterSettlement && afterRun && mode==Mode.Farm && source!=null && batchHost==source.Host)
                scan.BeginAfterDuty(actor,source,me.LastSettled,me.Sequence-1,observedOnly);
            else scan.Begin(actor);
        }
        private readonly HashSet<uint> newlyReceived = new();
        private HashSet<uint>? manualBatch;
        private BozjaLoot.OpeningOrder? preplanned;
        private string? batchHost;
        private (uint Job, int Set)? openingOrigin;
        private InventoryView? beforeDuty;
        private bool afterRun;
        private int completed;
        private void FinishScan()
        {
            if(scan.Result is not { } v || v.Character!=actor)
            {
                View=null;Plan=null;
                Log("Omni 库存查询失败 "+scan.Error);
                if(!Helping || !armed || openOnly || mode is not (Mode.Once or Mode.Farm) || !scan.Retryable)
                {
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_PREFLIGHT
                    bool notice=!Helping && (armed || openOnly || checkingStock);
#endif
                    Halt("未读到本角色的 Omni 库存，请重新核对。");
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_PREFLIGHT
                    if(notice)StockNotice=new(actor,Party.Zone,false,"Omni 库存未就绪",
                        ["请在 Omni「物品查询」确认已切到当前角色，然后重新检查。"]);
#endif
                    return;
                }
                // A helper always passes and receives no gear plan. Only enforce
                // the job and free-space guards. Never import local item totals.
                v=new InventoryView(actor);
                try{InventoryPort.Read(v,countsOnly:true);}
                catch(InvalidOperationException){Halt("背包空位未就绪");return;}
            }
            v.SessionStartedUtc=stockSince;
            View=v;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(DebugOutput.Enabled && v.Host.Length!=0)Log($"库存路径 Omni 预排={preplanned!=null} · {v.FieldSummary} {v.CoverageDebug()}");
#endif
            v.ObservedScope = observedOnly && v.Host.Length != 0;
            v.TargetJobsMask=config.TargetJobsFor(v.Character);
            if(v.Host.Length!=0 && (mode==Mode.Farm || openOnly))
            {
                batchHost ??= v.Host;
                openingOrigin ??= (v.Job,v.Set);
                if(batchHost!=v.Host){Halt("库存宿主发生变化，请重新检查");return;}
                if(openingOrigin!=(v.Job,v.Set)){Halt("原职业或套装变化，请重新检查");return;}
            }
            if(openOnly)
                manualBatch ??= BozjaLoot.Boxes.Where(id=>v.BagCount(id)==1 && v.Slots.ContainsKey(id)).ToHashSet();
            if(afterRun && beforeDuty is { } prev)
            {
                if(prev.Character!=v.Character || prev.Job!=v.Job){Halt("出本后角色或职业变化");return;}
                newlyReceived.Clear();
                foreach(var box in BozjaLoot.Boxes)
                    if(prev.Bag.GetValueOrDefault(box)==0 && v.BagCount(box)==1 && v.Slots.ContainsKey(box) &&
                        (mode!=Mode.Farm || (me.Held & (1<<(int)(box-30137)))==0)) newlyReceived.Add(box);
                Log("出本核对新增箱="+string.Join(",",newlyReceived)+" 通关="+completed+
                    " · 已重新查询 Omni 库存",true);
                beforeDuty=null;
            }
            bool CanOpen(uint id) => openOnly ? manualBatch?.Contains(id)==true :
                mode!=Mode.Farm || afterRun && newlyReceived.Contains(id);
            var data=BozjaLoot.Plan(actor,v.Job,v.DisplayCount,v.BagCount,
                v.CanSwitch,v.BagFree,reserve,v.FreeArmory,CanOpen,v.Prepared??preplanned,v.TargetJobsMask);
            preplanned=null;
            Plan=data;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            AuditGear(v,data);
            if(StopForStock(v,data))return;
#elif BZ_PREFLIGHT
            if(StopForStock(v,data))return;
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            BeginRepair(v);
            if (data.Unknown == 0 && data.Missing > data.Eligible.Sum(x => (int)x))
                ExplainBlockedGear(v, data);
#endif
            var reward=Rewards.Evaluate(data,EffectiveKeep,
                v.ObservedScope || v.CountComplete(BozjaLoot.Idol), v.GoalsVerified(EffectiveKeep),
                allowAssist:mode==Mode.Farm && !Helping);
            int stale=v.StaleGear(data.TargetJobsMask);
            string planLabel = data.Action==BozjaLoot.Step.Complete && !reward.Complete ?
                (stale>0?"请到「装备 → 仓库」更新旧记录":"所选职业还需核对库存") : data.Action switch
                {
                    BozjaLoot.Step.Unknown=>"等候核实", BozjaLoot.Step.Open=>"本职业开箱", BozjaLoot.Step.Switch=>"切职业开箱",
                    BozjaLoot.Step.Full=>"背包空间不足", BozjaLoot.Step.Farm=>"可继续补缺", BozjaLoot.Step.Complete=>"已集齐",
                    BozjaLoot.Step.Retrieve=>"仓库中另有装备箱", BozjaLoot.Step.ArmoryFull=>"兵装库已满", _=>"待核职业、主手或已有装备箱"
                };
            var facts=$"Omni 所选职业 {data.TargetOwned-stale}/{data.TargetTotal} 件，确认缺 {data.Missing} 件，待核 {data.Unknown+stale} 件，背包空 {v.BagFree} 格，{planLabel}";
            Log(facts+" · "+reward.Reason+$" 地点完整={v.Complete} 请求已查={observedOnly} 生效={v.ObservedScope} 卡={v.CardUnlocked} 背包雕像={v.BagCount(BozjaLoot.Idol)} 箱="+
                string.Join("/",BozjaLoot.Boxes.Select(x=>v.Bag.GetValueOrDefault(x))),mode==Mode.Off);
            if(mode==Mode.Off && !openOnly)
            {
                if(v.SourceNote.Length>0) Log(v.SourceNote,true);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                Log($"核查来源 {string.Join(" / ",v.ScopeRows)} · {v.FieldSummary}");
                foreach(var id in v.Found)
                    Log($"已查记录 {id} ×{v.Observed(id)} {v.Locations(id)}");
#endif
                Go(Stage.Finish,facts);return;
            }
            if(afterRun && me.Has(Signal.LastRun))
            {Finish("本轮已分配并核对入包，退出后保留装备箱，已停止刷取");return;}
            if(mode==Mode.Once && afterRun){Finish("本轮已完成，装备箱已保留");return;}
            if(!Helping && !BozjaLoot.ValidTargets(v.TargetJobsMask))
            {Halt("目标职业设置无效，请重新选择本角色的收集目标");return;}
            // Once normally accepts all when no inventory is known. With a subset, that could
            // roll on an item the player explicitly excluded.
            if(mode==Mode.Once && !Helping && BozjaLoot.Restricted(v.TargetJobsMask) &&
                (data.Action==BozjaLoot.Step.Unknown || data.Unknown!=0))
            {Halt("目标职业的装备或箱子尚未核实，暂停自动投点");return;}
            if(mode==Mode.Farm && Helping && completed>=limit){Finish("已达到本次通关上限");return;}
            // A local stop or read-only review is not a duty. LowSpace still vetoes
            // every real queue, including one requested by another party member.
            bool funded=false,review=false;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(mode==Mode.Farm && !Helping && data.Unknown==0 && data.Action!=BozjaLoot.Step.Unknown)
            {
                funded=FullyFunded(v,reward,data.Missing);
                review=CanReview(v,reward,data.Missing);
            }
#endif
            if(mode==Mode.Farm && !Helping || openOnly)
            {
                if(data.Action is BozjaLoot.Step.Open or BozjaLoot.Step.Switch)
                {
                    if(!openOnly && !config.OpenCoffers){Finish("已有可开装备箱，自动开箱未启用");return;}
                    if(!openOnly)
                    {
                        var current=Game.Party();
                        if(!bound.SameParty(current) || bound.Leader!=current.Leader)
                        {Halt("开箱前队伍或队长变化，已保留");return;}
                    }
                    if(openOnly)
                    {
                        if(manualBatch==null || !manualBatch.Remove(data.Box))
                        {Finish("本次可开箱清单已变化或该箱已处理，请重新检查");return;}
                    }
                    else
                    {
                        if(!afterRun || !newlyReceived.Remove(data.Box))
                        {Halt("本轮未核实该箱新增，已保留");return;}
                    }
                    use.Begin(v,data.Box,data.Job,reserve,v.ObservedScope,config.GearRetries,config.GearTimeoutSeconds);
                    if(!use.Running){ Halt(use.Error.Length>0?use.Error:"换装开箱未开始"); return; }
                    // Share the exact set from which the first box was removed. No new
                    // receipts may enter it, and consuming its last entry is still valid.
                    bool manual=openOnly;
                    var remaining=manual ? manualBatch! : newlyReceived;
                    var sequence=me.Sequence;
                    long gearMs=1_000L*Math.Clamp(config.GearTimeoutSeconds,4,120);
                    long budget=120_000+2*gearMs+remaining.Count*(145_000+gearMs);
                    deadline=Now+Math.Min(budget,1_305_000L);
                    bool MayOpen()
                    {
                        if(step!=Stage.Inspect || cancelled || me.Has(Signal.LastRun) || Now>=deadline ||
                           actor!=v.Character || me.Sequence!=sequence || batchHost!=v.Host ||
                           config.TargetJobsFor(actor)!=data.TargetJobsMask ||
                           openingOrigin!=(v.Job,v.Set) || manual!=openOnly ||
                           !ReferenceEquals(remaining,manual ? manualBatch : newlyReceived))return false;
                        var current=Game.Party();
                        if(current.Zone==Territory)return false;
                        return manual || armed && mode==Mode.Farm && !Helping && config.OpenCoffers &&
                            afterRun &&
                            bound.SameParty(current) && bound.Leader==current.Leader;
                    }
                    use.AllowFollowing(remaining,MayOpen);
                    Log($"核对并开启 box={data.Box} job={data.Job} gear={data.Item} 本批剩余={remaining.Count}");
                    return;
                }
                if(openOnly){Finish(facts);return;}
                if(!reward.CanReady && !(data.Action==BozjaLoot.Step.Full && (funded || review)))
                {
                    Halt(data.Action switch
                    {
                        BozjaLoot.Step.Unknown=>"存放位置未核全，先同步 Omni 库存",
                        BozjaLoot.Step.Full=>$"背包空位不足，当前空 {v.BagFree} 格，保留 {reserve} 格后再腾 {Math.Max(1,reserve+1-v.BagFree)} 格才能开箱",
                        _=>reward.Reason
                    });
                    return;
                }
                if(completed>=limit){Finish("已达到本次通关上限");return;}
            }
            var readyParty=Game.Party();
            if(!bound.SameParty(readyParty) || bound.Leader!=readyParty.Leader || !InventoryPort.Ready(actor))
            {Halt("队伍或队长已变更，或角色正忙");return;}
            int nextSpace=FarmTiming.NextSpace(v.BagFree,reserve);
            bool shortForQueue=nextSpace<0 && (mode!=Mode.Farm || !Helping && reward.WantsRun && !funded && !review);
            if(shortForQueue)
            {Halt($"背包空 {v.BagFree} 格，下轮需 {reserve+FarmTiming.RewardSlots} 格（预留 {reserve}，奖励 {FarmTiming.RewardSlots}）。请再腾 {-nextSpace} 格后重新开始。理想化装备可手动存入收藏柜。");return;}
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(!redeemOnly)
            {
            combat.ExternalRotation=ExternalRotation;
            combat.OutputOnly=LocalMovement;
            if(!MovementReady(ExternalRotation && LocalMovement)){Halt(MovementNotice);return;}
#endif
            if(!combat.Probe(config.Preset??"",out string why)){Halt(why);return;}
            if(!Nav.IsPluginEnabled()){Halt("请先启用 Navex");return;}
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            }
#endif
            afterRun=false;manualBatch=null;
            newlyReceived.Clear();
            beforeDuty=v;
            me.Free=v.BagFree;me.Missing=data.Missing;
            me.Quota=FarmTiming.Pack(data.Eligible,v.ObservedScope);
            me.MissingParts=FarmTiming.Pack(data.Need,v.ObservedScope);
            me.Keep=Math.Clamp(EffectiveKeep,0,999);
            me.UsableHeld=0;
            me.Held=mode==Mode.Once && !v.ObservedScope && !v.Complete ? 0 : data.Held;
            me.Flags=Signal.CombatReady | (reserve<<FarmTiming.SpaceShift);
            me.ObserveIdols(v.BagCount(BozjaLoot.Idol),false);
            if(nextSpace<0)me.Flags|=Signal.LowSpace;
            if(data.Action!=BozjaLoot.Step.Unknown && data.Unknown==0)me.Flags|=Signal.InventoryKnown;
            // Unknown coffer metadata must never turn a known full collection into a request for all slots.
            if(mode==Mode.Once && data.Unknown==0 && data.Missing==0 && data.TargetOwned==data.TargetTotal)
                me.Flags|=Signal.InventoryKnown;
            if(Helping)me.Flags|=Signal.Helper;
            if(mode==Mode.Farm && !Helping)
            {
                me.Flags|=reward.Flags;
                if(reward.WantsRun)me.Flags|=Signal.WantsRun;
            }
            me.Need=0;
            for (int i=0;i<5;i++)
            {
                if(v.Live.GetValueOrDefault(BozjaLoot.Boxes[i])>0)me.Held|=1<<i;
                if(Helping)continue;
                if(data.Need[i]>0)me.Need|=1<<i;
                if(data.Eligible[i]>0 && (data.Held&(1<<i))==0)me.Need|=1<<(i+8);
            }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(redeemOnly)me.Flags|=RedemptionVote.Only;
            if(funded && me.Has(Signal.InventoryKnown))
            {
                if(!redeemThisRun)me.Flags|=RedemptionVote.Funded;
                // A direct exchange does not require an equippable job. The independent
                // preview must still prove every item and price before publishing Offer.
                else if(data.Action is BozjaLoot.Step.NoJob or BozjaLoot.Step.Retrieve or BozjaLoot.Step.ArmoryFull)
                    me.Flags&=~Signal.GoalsPending;
            }
            if(TryPreview(v,reward))return;
            if(redeemOnly && (me.Missing>0 || !reward.Complete))
            {Halt("本次只兑换。请检查装备、雕像和收集目标，未报名");return;}
#endif
            Go(Stage.Ready,"等全员完成检查"+(mode==Mode.Farm?" · "+reward.Reason:""),mode==Mode.Farm?600_000:150_000);
        }

        private void Finish(string why)
        {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            ReleaseRepair();
#endif
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            StopChannel();
#endif
            armed=false;mode=Mode.Off;
            Go(Stage.Finish,why);
        }
        internal void Halt(string reason)
        {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            reviewing=ReviewKind.None;
            panel.Cancel();
            CancelVouchers();
            CancelIdolTravel();
            ReleaseRepair();
#endif
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_PREFLIGHT
            StockNotice=null;checkingStock=false;
#endif
            // A second Stop on an idle client must never withdraw a teammate's new run.
            bool withdraw=armed && me.Sequence==1 && step is (Stage.Inspect or Stage.Ready);
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            withdraw&=words==null;
            StopChannel(withdraw:!cancelled || stopSource is "停止指令" or "面板停止" or "Omni 中断");
#endif
            if(withdraw)me.Flags|=Signal.PreparationCancelled;
            else me.Flags&=~Signal.PreparationCancelled;
            groundAt=0;cancelled=false;armed=false;mode=Mode.Off;scan.Cancel();use.Cancel();
            Round.Cancel();
            duty?.Stop();duty=null;
            if(!combat.End())reason+="，战斗预设归还待核对";
            if(Round.State==Phase.RouteLost)reason+="，原移动路线待核查";
            Go(Stage.Halt,reason);
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(withdrawal!=null)
            {
                withdrawalReason=reason;
                Message=reason+"，本地已停止，等待向原小队发送一次停止通知";
            }
#endif
            if(team!=null)Publish(Now);
        }
        internal bool SettlingInventory => use.Running
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            || ReceiptInFlight
#endif
            ;
        internal void SettleInventory()
        {
            use.Cancel();use.Tick();
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(ReceiptInFlight){voucher!.Cancel();voucher.Tick();}
#endif
        }
        internal void ReportInventory()
        {
            if (use.RecoveryNote is { Length: > 0 } note)
                DebugOutput.Warn($"[BozjaDuo {Revision}] 停止后未结算 · {note}");
        }
        internal void Shutdown(bool drainInventory = false)
        {
            try
            {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                panel.Readable=false;panel.Cancel();
#endif
                if(Active || armed || combat.Running || Round.Active) Halt("模块已停用");
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                else ReleaseRepair();
#endif
                if (drainInventory) use.Cancel();
                else { use.Stop(); ReportInventory(); }
                combat.End();Round.Leave();
            }
            finally
            {
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
                StopChannel();
#endif
                team?.Dispose();team=null;
            }
        }
        private Phase lastPhase;
        private string lastCombat="";
        internal void Update()
        {
            var now=Now;
            if(cancelled)Halt(stopSource.Length==0?"已中止":"已中止 · "+stopSource);
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(withdrawal is {} finalPost){Withdraw(now,finalPost);return;}
#endif
            var ps=DalamudServices.PlayerState;
            if(!ps.IsLoaded || ps.ContentId==0)
            {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                panel.Readable=false;panel.Cancel();
                if(reviewing!=ReviewKind.None)AbortReview();
#endif
                return;
            }
            if(actor!=ps.ContentId)
            {
                if(actor!=0)
                {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                    DropRepair();ParkReviews();RedeemChoice=true;voucherNote="";
#endif
                    Shutdown();local=default;View=null;Plan=null;helperOwner=0;
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_PREFLIGHT
                    StockNotice=null;checkingStock=false;
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                    audit="";JobPrompt=false;nextWear=0;Materials=null;WearPieces=0;MinWear=0;RepairLine="8级暗物质与耐久待核对";
#endif
                    jobDeadline=0;bound=default;Party=default;Selected=Role.None;
                    me=default;Names.Clear();Board="";armed=false;pendingStart=null;
                    Interlocked.Exchange(ref pending,null);
                }
                stockSince=DateTimeOffset.UtcNow;
                actor=ps.ContentId;nextSample=0;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                ResumeReviews();
#endif
            }
            if(!InventoryPort.Same(actor))
            {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                panel.Readable=false;panel.Cancel();
                if(reviewing!=ReviewKind.None)AbortReview();
                InvalidateRepair();
#endif
                return;
            }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            PollRepair();
            CheckWear(now);
#endif
            if(now>=nextSample)
            {
                nextSample=now+(Active?190:850);
                var p=Game.Party();
                if(!armed || step is Stage.Ready or Stage.Inspect) RefreshParty(p);
                if(armed && step is not (Stage.Exit or Stage.Outside) && p.Valid && (!bound.SameParty(p) ||
                    step is not (Stage.Enter or Stage.Center or Stage.Fight) && p.HasLeader && p.Leader!=bound.Leader))
                { Halt("队伍成员发生变化");return; }
                Publish(now);
            }
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(words!=null && armed && !PollChannel(now))return;
#endif
            if(Interlocked.Exchange(ref pending,null) is { } request)
            {
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
                if((request.Command=="settle" || request.Command.StartsWith("party ",StringComparison.Ordinal)) &&
                    (!SameChannelRoster(request.ForParty,Game.Party()) || cancelled))
                {Message="队伍已变化，请重新开始";return;}
#endif
                // Preserve only this already-settled round's request to keep boxes
                // across a loading screen. Normal actions still expire after 3 s.
                bool keep=request.Command=="last" && request.KeepRound>0 && request.KeepRound==me.Round &&
                    armed && step==Stage.Exit && now<deadline && me.Has(Signal.ReadyToExit) &&
                    request.ForParty.SameParty(bound) && request.ForParty.Leader==bound.Leader;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                if(request.ReviewZone is uint origin && origin!=DalamudServices.ClientState.TerritoryType)
                {Message="区域已变化，请重新检查。";return;}
#endif
                if(request.Character==actor && now>=request.Queued &&
                    (request.KeepRound>0 ? keep : now-request.Queued<=3000))
                    Dispatch(request.Command);
                else Log("角色已改变或命令已超时，请重新确认",true);
            }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(reviewing!=ReviewKind.None){TickReview();return;}
            Preview(trip==null && !redeemStarting && !redeemArrived);
            if(trip!=null){AdvanceIdolTravel();return;}
            if(ReceiptInFlight || redeemStarting || redeemArrived){AdvanceVouchers();return;}
#endif
            if(jobDeadline!=0){UpdateJob();return;}
            if(groundAt!=0)
            {
                var currentParty=Game.Party();
                if(now-groundAt is <0 or >=12000 || groundParty.Zone!=currentParty.Zone ||
                    !groundParty.SameParty(currentParty) || groundParty.Leader!=currentParty.Leader)
                {Halt("下坐骑状态未确认，请检查角色和队伍");return;}
                if(dismountSent)
                {
                    if(InventoryPort.Ready(actor))
                    {groundAt=0;Log(Message="已下坐骑，角色空闲",true);}
                    return;
                }
                if(!InventoryPort.GroundSample(actor,out var here) || Vector3.DistanceSquared(here,groundPosition)>0.0025f ||
                    now-groundAt>3000)
                {Halt("坐骑或位置发生变化，已停止");return;}
                if(now-groundAt>=850 && !cancelled)
                {
                    dismountSent=true;
                    InventoryPort.Dismount();
                    Log(Message="已请求下坐骑，等待游戏确认",true);
                }
                return;
            }
            if(use.Running)
            {
                if(step!=Stage.Halt)
                {
                    if(deadline>0 && now>=deadline)Halt("本批开箱超时，停止后续操作并核对归还");
                    else if(cancelled || me.Has(Signal.LastRun) || !openOnly &&
                        (!armed || mode!=Mode.Farm || Helping || !config.OpenCoffers))
                        Halt("已停止后续开箱，正在核对归还");
                    else if(armed)
                    {
                        var openingParty=Game.Party();
                        if(!bound.SameParty(openingParty) || bound.Leader!=openingParty.Leader)
                            Halt("开箱期间队伍或队长变化，停止后续操作并核对归还");
                    }
                }
                // Cancellation forbids new uses but must let the existing receipt
                // and any pending return settle, even after the batch deadline.
                use.Tick();
                if(step!=Stage.Halt)Message=use.Status;
                if(!use.Running)
                {
                    Log($"开箱 opened={use.Opened} restored={use.Restored} pending={use.Pending} confirmed={use.ConfirmedCount} {use.Error}",true);
                    if(step==Stage.Halt)return;
                    if(cancelled || !use.Opened || !use.Restored || use.Pending || use.Error.Length!=0)
                    {Halt(use.Error.Length>0?use.Error:"已停止，请核对开箱和装备");return;}
                    BeginScan(afterOpening:true);
                }
                return;
            }
            if(!Active)return;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            // A temporary settlement owns its scan. FinishScan would prepare a fresh queue.
            if(armed && step==Stage.Inspect && me.Has(SettleInvite))
            {
                if(now>=deadline){Halt("同机分配确认超时，请手动分配");return;}
                if(scan.Running || now>=nextPoll){nextPoll=now+175;WaitForSettle(now);}
                return;
            }
#endif
            if(deadline>0 && now>=deadline){Halt("阶段超时，已停止 · "+Message);return;}
            if(scan.Running)
            {
                scan.Tick();
                if(!scan.Running)FinishScan();
                return;
            }
            if(armed)TickRun(now);
        }
    }

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    private sealed partial class Session
    {
        // Transient consent only. Never set InventoryKnown from a four-bag read.
        private const int SettleInvite = Signal.SettleInvite, SettleAck = 1 << 12;
        private const int BoxBits = 31;
        private int settleTargets;
        private static string BoxCounts(int mask) =>
            string.Join("/", Enumerable.Range(0, 5).Select(i => (mask >> i) & 1));

        private bool AtClearedDuty(Roster p) =>
            !cancelled && p.HasLeader && p.Self == actor && p.Zone == Territory &&
            DalamudServices.ClientState.TerritoryType == Territory &&
            GameState.ContentFinderCondition == DutyPort.FinderId && GameState.IsDutyCompleted &&
            InventoryPort.Same(actor) && InventoryPort.Job != 0 && !Game.Combat &&
            CanObserveSettleLife();

        private InventoryView? ReadSettleBags(out int held)
        {
            held = 0;
            var sample = new InventoryView(actor);
            try { InventoryPort.Read(sample, countsOnly: true); }
            catch (InvalidOperationException e) { Halt("背包未就绪，请手动分配 · " + e.Message); return null; }
            for (int i = 0; i < BozjaLoot.Boxes.Length; ++i)
            {
                int count = sample.Bag.GetValueOrDefault(BozjaLoot.Boxes[i]);
                if (count is < 0 or > 1) { Halt("唯一装备箱数量异常，请手动分配"); return null; }
                held |= count << i;
            }
            return sample;
        }

        // Each client must request this after victory. No resume, role or other client's
        // command is consent to settle. Work begins only after the second shared barrier.
        private void BeginSettle()
        {
            if (config.ViaParty(actor) || UsingChannel)
            { Log(Message = "通关后临时分配仅限同一台电脑。不同电脑请手动分配。", true); return; }
            if (!AtClearedDuty(Party) || team == null || combat.Running || Round.Active)
            { Log(Message = "请在博兹雅堡垒追忆战通关且战斗结束后确认分配", true); return; }
            reserve = Math.Clamp(config.Reserve, 0, 100);
            settleTargets = config.TargetJobsFor(actor);
            if (!Helping && (JobPrompt || !BozjaLoot.ValidTargets(settleTargets)))
            { Log(Message = "目标职业未确认，请手动分配", true); return; }
            var view = ReadSettleBags(out int held);
            if (view == null) return;
            bound = Party;
            jobAtStart = view.Job;
            localRun = openOnly = observedOnly = afterRun = queued = confirmedEnd = false;
            pendingStart = null;
            completed = 1;
            noPeerSince = lastReady = nextPoll = 0;
            epochs = settledEpochs = [];
            duty = null;
            beforeDuty = view;
            View = null;
            Plan = null;
            newlyReceived.Clear();
            mode = Mode.Once;
            armed = true;
            me = new Signal
            {
                Sequence = 1, Round = Party.IsLeader ? Random.Shared.NextInt64(1, long.MaxValue) : 0,
                Flags = SettleInvite, Free = view.BagFree, Held = held
            };
            me.Keep=Math.Clamp(EffectiveKeep,0,999);
            me.ObserveIdols(view.Bag.GetValueOrDefault(BozjaLoot.Idol),true);
            Go(Stage.Inspect, $"头身手腿脚 {BoxCounts(held)}，空位 {view.BagFree}。等待同机全员确认分配", 60_000);
            Publish(Now);
        }

        private bool AcceptSettleScan()
        {
            if (scan.Result is not { } v || v.Character != actor || v.Job != jobAtStart ||
                v.Host.Length == 0 || v.ObservedScope || v.BagFree != me.Free)
            { Halt("本角色的 Omni 库存未核实，请手动分配。"+scan.Error); return false; }
            v.SessionStartedUtc=stockSince;
            v.TargetJobsMask = settleTargets;
            int? Count(uint id)
            {
                int? total = v.Total(id);
                return id is >=30142 and <=30226 && total == 0 && !v.ProvenAbsent(id) ? null : total;
            }
            var data = BozjaLoot.Plan(actor, v.Job, Count, v.BagCount, v.CanSwitch,
                v.BagFree, reserve, v.FreeArmory, _ => false, targetJobsMask: settleTargets);
            if (data.Unknown != 0 || data.Action == BozjaLoot.Step.Unknown || data.Held != me.Held)
            { Halt("目标装备或装备箱未核实，请手动分配"); return false; }
            int need = 0;
            for (int i = 0; i < BozjaLoot.Boxes.Length; ++i)
                if (data.Need[i] > 0) need |= 1 << i;
            int wanted = BitOperations.PopCount((uint)(need & ~me.Held));
            if (wanted > 0 && me.Free < reserve + wanted)
            { Halt($"本轮需为缺少的装备箱留出 {wanted} 格，另预留 {reserve} 格，请手动分配"); return false; }
            View = v;
            Plan = data;
            me.Missing = data.Missing;
            me.Need = need;
            me.Flags |= Signal.InventoryKnown;
            return true;
        }

        private void WaitForSettle(long now)
        {
            var current = Game.Party();
            if (!AtClearedDuty(current) || !bound.SameParty(current) || current.Leader != bound.Leader ||
                jobAtStart != InventoryPort.Job || config.ViaParty(actor) || UsingChannel ||
                !Helping && (JobPrompt || config.TargetJobsFor(actor) != settleTargets))
            { Halt("通关状态、角色、目标职业或同机队伍已变化，请手动分配"); return; }
            if (team is not { Complete: true } group)
            { readyAt = 0; return; }
            var leader = group.Leader;
            if (!bound.IsLeader && me.Round == 0 && leader.Step == Stage.Inspect &&
                leader.Mode == Mode.Once && leader.Round > 0 && leader.Has(SettleInvite) &&
                leader.Zone == Territory && leader.Current(now))
            {
                me.Round = leader.Round;
                Publish(now);
                return;
            }
            if (me.Round == 0) return;
            for (int i = 0; i < group.Rows.Length; ++i)
            {
                var peer = group.Rows[i];
                if (!peer.Current(now) || now - peer.Stamp > 1200 ||
                    peer.Self != group.Ids[i] || peer.Leader != bound.Leader ||
                    peer.Mode != Mode.Once || peer.Zone != Territory || peer.Job == 0 ||
                    peer.Sequence != me.Sequence || peer.Round != me.Round ||
                    peer.Step is not (Stage.Inspect or Stage.Won) || !peer.Has(SettleInvite) ||
                    peer.Has(SettleAck) && !peer.Has(Signal.Helper) && !peer.Has(Signal.InventoryKnown) ||
                    (peer.Held & ~BoxBits) != 0 || peer.Free is < 0 or > 140)
                {
                    readyAt = 0;
                    if (epochs.Length > 0 && peer.Current(now) && now - peer.Stamp <= 1200)
                        Halt("已确认队员退出或状态变化，请手动分配");
                    return;
                }
                if (epochs.Length > 0 && (epochs.Length != group.Rows.Length || epochs[i] != peer.Generation))
                { Halt("确认期间队员重载，请手动分配"); return; }
            }
            if (!me.Has(SettleAck))
            {
                if (epochs.Length == 0)
                {
                    epochs = group.Rows.Select(x => x.Generation).ToArray();
                    if (!Helping)
                    {
                        Message = "正在核对本角色的 Omni 库存和目标职业";
                        scan.Begin(actor);
                    }
                }
                if (!Helping)
                {
                    scan.Tick();
                    if (scan.Running || !AcceptSettleScan()) return;
                }
                Message = Helping ? "本角色打工，全部放弃，等待同机队员核对" :
                    $"需投点的部位（头身手腿脚）{BoxCounts(me.WantedBoxes)}，等待同机队员核对";
                me.Flags |= SettleAck;
                Log("全员确认通关，头身手腿脚与空位 " + string.Join("，", group.Rows.Select(x =>
                    $"{NameOf(x.Self)} {BoxCounts(x.Held)} 空{x.Free}")), true);
                Publish(now);
                return;
            }
            if (group.Rows.Any(x => !x.Has(SettleAck))) { readyAt = 0; return; }
            if (readyAt == 0) { readyAt = now; return; }
            if (now - readyAt < 400) return;
            var fresh = ReadSettleBags(out int checkHeld);
            if (fresh == null) return;
            if (checkHeld != me.Held || fresh.BagFree != me.Free || fresh.Job != jobAtStart ||
                !Helping && !SettleInventoryMatches(fresh))
            { Halt("确认期间装备、背包或职业已变化，请手动分配"); return; }
            beforeDuty = fresh;
            me.ObserveIdols(fresh.Bag.GetValueOrDefault(BozjaLoot.Idol),true);
            duty = new DutyPort(actor, bound.Leader, group.Ids);
            duty.Completed();
            confirmedEnd = true;
            // Collect itself requires every peer in Won/Loot before the first interaction.
            boxes=new();lastReady=0;
            Go(Stage.Won, "已确认本轮通关，仅分配并退出，保留背包中的装备箱", 300_000);
            Publish(now);
        }

        private bool SettleInventoryMatches(InventoryView live)
        {
            if (config.ViaParty(actor) || UsingChannel || JobPrompt || !me.Has(Signal.InventoryKnown) ||
                View is not { } v || v.Character != actor || live.Character != actor || live.Job != jobAtStart ||
                v.TargetJobsMask != config.TargetJobsFor(actor)) return false;
            for (uint id = 30142; id <= 30226; ++id)
                if (BozjaLoot.TargetsGear(v.TargetJobsMask, id) &&
                    live.Live.GetValueOrDefault(id) != v.Live.GetValueOrDefault(id)) return false;
            return true;
        }
    }
#endif

    private sealed partial class Session
    {
        private long[] epochs=[], settledEpochs=[];
        private long noPeerSince, lastReady;
        private BoxLedger boxes=new();
        private bool queued;
        private int pulls;
        private bool lastReported;
        private long waitAfterExit;
        private uint returnedZone;
        private uint jobAtStart;
        private bool confirmedEnd;
        private bool? pendingStart;

        private bool Consensus(long now)
        {
            if(team is not {Complete:true} group || epochs.Length!=group.Rows.Length)return false;
            for(int i=0;i<group.Rows.Length;i++)
            {
                var peer=group.Rows[i];
                if(!peer.Current(now) || peer.Round!=me.Round || peer.Sequence!=me.Sequence || 
                   peer.Mode!=mode || peer.Generation!=epochs[i] || peer.Step is Stage.Halt or Stage.Off)return false;
            }
            return true;
        }

        private bool UsingChannel =>
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            words!=null;
#else
            false;
#endif
        private uint[] jobsWhenReady=[];
        private void PrepareDuty(Team t)
        {
            jobAtStart=InventoryPort.Job;
            jobsWhenReady=bound.IsLeader?ReadPartyJobs(bound):[];
            duty=new DutyPort(actor,bound.Leader,t.Ids);
        }

        // A channel receipt is not permission to queue for a different roster.
        // Current public party data can veto the action but is not an online indicator.
        private static uint[] ReadPartyJobs(Roster party)
        {
            if(!party.HasLeader)return [];
            var list=new uint[party.Count];
            for(int i=0;i<list.Length;i++)
            {
                if(Game.PartyMember(party[i]) is not { Job:>0 } member)return [];
                list[i]=member.Job;
            }
            return list;
        }
        private static bool PartyJobsMatch(Roster party,uint[] original)
        {
            if(!party.HasLeader || original.Length!=party.Count)return false;
            for(int i=0;i<original.Length;i++)
                if(Game.PartyMember(party[i]) is not { Job:>0 } member || member.Job!=original[i])return false;
            var now=Game.Party();
            return now.HasLeader && now.Self==party.Self && now.Leader==party.Leader &&
                   now.Zone==party.Zone && now.SameParty(party);
        }

        private void Ready(long now)
        {
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(words is { } w)
            {
                if(team==null){Halt("小队已解散");return;}
                ReadyChannel(w,team,now);return;
            }
#endif
            // Complete is a snapshot taken by Publish, not a lease. It may expire between ticks.
            if(team is not {Complete:true} t || t.Rows.Any(x=>!x.Current(now) || now-x.Stamp>1200))
            {readyAt=0;Message="等全员刷新报名状态";return;}
            var job=InventoryPort.Job;
            if(job==0){readyAt=0;Message="等待本机职业载入";return;}
            if(!bound.SameParty(Party) || bound.Leader!=Party.Leader || job!=View?.Job)
            {Halt("队长、队员或职业有变化");return;}
            // A Ready poll can precede the publication of our own scan result or round echo.
            // Never use that preceding frame for consensus, even if its stamp is recent.
            if(!t.Rows.Any(x=>x.Self==actor && x.Generation==me.Generation && x.Mode==mode &&
                x.Step==Stage.Ready && x.Sequence==me.Sequence && x.Round==me.Round && x.Job==job))
            {readyAt=0;Publish(now);return;}
            if(!bound.IsLeader && epochs.Length==0)
            {
                var lead=t.Leader;
                if(lead.Step==Stage.Ready && lead.Mode==mode && lead.Sequence==me.Sequence && lead.Round>0 &&
                   lead.Round!=me.Round)
                {
                    me.Round=lead.Round;
                    Publish(now);
                    return; // Verify the echo on the next sample, including a busy MMF gate.
                }
            }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(mode==Mode.Farm && me.Round>0 && SettleVouchers(t,now))return;
            bool only=redeemOnly || t.Rows.Any(s=>s.Has(RedemptionVote.Only) && s.Step==Stage.Ready &&
                s.Mode==Mode.Farm && s.Sequence==me.Sequence && s.Round==me.Round);
            if(mode==Mode.Farm && (only || t.Rows.Any(s=>s.Has(RedemptionVote.Funded))))
            {
                bool aligned=me.Round>0 && t.Rows.All(s=>s.Leader==bound.Leader && s.Round==me.Round &&
                    s.Sequence==me.Sequence && s.LastSettled==me.LastSettled && !s.Has(Signal.LastRun) &&
                    (s.Step==Stage.Ready && s.Mode==Mode.Farm || s.Step==Stage.Finish && s.Mode==Mode.Off));
                if(aligned && t.Rows.All(s=>s.Has(Signal.Helper) || s.Has(Signal.InventoryKnown) &&
                    (s.Missing==0 && s.Has(Signal.GoalsDone) || s.Missing>0 &&
                     (s.Has(RedemptionVote.Offer) || s.Has(RedemptionVote.Funded)))))
                {
                    Finish(me.Has(RedemptionVote.Funded) && redeemThisRun ? voucherNote :
                        t.Rows.Any(s=>!s.Has(Signal.Helper) && s.Has(RedemptionVote.Funded))
                        ? "全队雕像已够。有队员未选择兑换或需要核对兑换条件，本次未兑换。"
                        : "收集目标已完成");
                    return;
                }
                if(only)
                {
                    readyAt=0;
                    if(aligned || t.Rows.Any(s=>s.Step==Stage.Halt && s.Self!=actor))
                    {Halt("仅兑换，队友已停止或目标尚未满足，未报名");return;}
                    Message="仅兑换，等待队友核对装备";return;
                }
            }
#endif
            // A client can finish its post-duty scan before a new round has been
            // proposed or echoed. The preceding settlement can only end the run.
            if(me.LastSettled>0 && settledEpochs.Length==t.Rows.Length)
            {
                for(int i=0;i<t.Rows.Length;i++)
                {
                    var peer=t.Rows[i];
                    if(peer.Generation!=settledEpochs[i])
                    {Halt("出本核对期间有队员重载模块");return;}
                    if(peer.Leader!=bound.Leader || peer.Sequence!=me.Sequence ||
                       peer.LastSettled!=me.LastSettled || peer.Mode!=Mode.Off)continue;
                    if(peer.Step==Stage.Halt){Halt("有队员在出本核对后停止");return;}
                    if(peer.Step==Stage.Finish){Finish("有队员已结束刷取，全队停止报名");return;}
                }
            }
            // One live Inspect covers the initial scan and a bounded multi-job
            // batch. The grace period also covers the final scan after restoration.
            if(epochs.Length==0 && t.Rows.Any(x=>x.Self!=actor && x.Step==Stage.Inspect &&
                x.Mode==mode && x.Leader==bound.Leader && x.Sequence==me.Sequence && x.LastSettled==me.LastSettled))
            {
                const long prepLimit=75_000+1_305_000;
                if(noPeerSince==0)noPeerSince=now;
                deadline=Math.Max(deadline,Math.Min(now,noPeerSince+prepLimit)+150_000);
                readyAt=0;Message="等待队友核对背包、开箱并恢复职业";return;
            }
            if(me.Round==0)return;
            // A peer can finish between two clients' ready polls. Its matching
            // terminal report may confirm completion, never authorize a new queue.
            if(mode==Mode.Farm && t.Rows.All(s=>s.Current(now) && s.Round==me.Round &&
                s.Sequence==me.Sequence && s.Leader==bound.Leader &&
                (s.Has(Signal.Helper) || s.Has(Signal.InventoryKnown) && !s.Has(Signal.WantsRun) &&
                    (s.Missing==0 || s.Has(Signal.GoalsPending))) &&
                ((s.Step==Stage.Ready && s.Mode==Mode.Farm) || (s.Step==Stage.Finish && s.Mode==Mode.Off))))
            {
                Finish(t.Rows.All(s=>s.Has(Signal.Helper)) ? "全队均为打工模式，没有刷取需求" :
                    t.Rows.All(s=>s.Has(Signal.Helper) || s.Has(Signal.GoalsDone)) ? "有需求的队员均已达成收集目标" :
                    "当前已无可刷目标，仍有缺件、库存或个人奖励待核对");
                return;
            }
            if(t.Rows.Any(x=>x.Step==Stage.Finish && x.Round==me.Round && x.Sequence==me.Sequence))
            { Finish("本轮已结束，无需再排队");return; }
            if(t.Rows.Any(x=>x.Step==Stage.Halt && x.Round==me.Round && x.Sequence==me.Sequence))
            { Halt("有队员停止");return; }
            bool needsQueue=mode==Mode.Once || t.Rows.Any(x=>x.Current(now) && x.Step==Stage.Ready &&
                x.Mode==mode && x.Leader==bound.Leader && x.Sequence==me.Sequence && x.Round==me.Round &&
                x.LastSettled==me.LastSettled && x.Has(Signal.WantsRun) && !x.Has(Signal.Helper) &&
                !x.Has(RedemptionVote.Offer) && !x.Has(RedemptionVote.Funded) && !x.Has(RedemptionVote.Only));
            if(me.Has(Signal.LowSpace) && needsQueue)
            {Halt($"背包空 {me.Free} 格，下轮请再腾 {-FarmTiming.NextSpace(me)} 格后重新开始");return;}
            if(epochs.Length==0)
            {
                var leader=bound with {Self=bound.Leader};
                if(!Team.CanQueue(leader,t.Rows,now,me.Round,mode,(int)me.Sequence,out var reason))
                {
                    Message=reason;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                    if(reason=="等待全队就绪")
                    {
                        foreach(var x in t.Rows)
                        {
                            if(x.Self==actor || !x.Current(now))continue;
                            string? wait=x.Step switch
                            {
                                Stage.Halt=>"已停止，请先核对该端提示",
                                Stage.Inspect=>"正在核对背包或恢复职业",
                                Stage.Off=>"尚未启动",
                                Stage.Ready when x.Mode!=mode=>"刷取方式不同",
                                Stage.Ready when needsQueue && x.Has(Signal.LowSpace)=>"背包空间不足",
                                Stage.Ready when !x.Has(Signal.CombatReady)=>"战斗预设尚未就绪",
                                Stage.Ready when x.Round!=me.Round=>"正在确认本轮",
                                _=>null
                            };
                            if(wait!=null){Message=NameOf(x.Self)+" · "+wait;break;}
                        }
                    }
#endif
                    if(reason=="全队已无可刷取的缺件")Finish(reason);
                    return;
                }
                noPeerSince=0; // Queue measures any later loss of consensus independently.
                epochs=t.Rows.Select(x=>x.Generation).ToArray();
                PrepareDuty(t);
                me.Flags|=Signal.RotationOn; // preflight acknowledged by this client
                Publish(now);
                return;
            }
            if(!Consensus(now))
            {
                // All rows above are fresh and the local echo matches. Report the actual mismatch.
                Halt(epochs.Length!=t.Rows.Length || t.Rows.Where((x,i)=>x.Generation!=epochs[i]).Any()
                    ? "报名确认期间有队员重载模块" : "报名确认期间队员轮次、模式或运行状态改变");
                return;
            }
            if(!bound.IsLeader)
            {
                if(t.Leader.Step==Stage.Queue)
                {
                    Go(Stage.Queue,"等待队长的参加确认",110_000);
                    if(me.LastSettled>0)Publish(now);
                }
                return;
            }
            if(!Team.CanQueue(bound,t.Rows,now,me.Round,mode,(int)me.Sequence,out var why))
            {Message=why;readyAt=0;return;}
            if(t.Rows.Any(x=>!x.Has(Signal.RotationOn))) {readyAt=0;return;}
            if(!InventoryPort.Ready(actor)){readyAt=0;return;}
            if(readyAt==0 || now-readyAt>1200){readyAt=now;return;}
            // Preserve the initial start guard. On a repeat run, require proof
            // that every client has published again after this full Ready sample.
            if(me.LastSettled>0 ? t.Rows.Any(peer=>peer.Stamp<=readyAt) : now-readyAt<600)return;
            var current=Game.Party();
            if(!current.IsLeader || !bound.SameParty(current) || bound.Leader!=current.Leader ||
               InventoryPort.Job!=jobAtStart){Halt("开本时队伍、队长或职业改变");return;}
            Go(Stage.Queue,"队长正在报名博兹雅堡垒追忆战",110_000);
            Publish(now);
        }

        internal void Start(bool restart)
        {
            if(!armed || duty==null || step is not (Stage.Queue or Stage.Enter))return;
            if(restart!=lastReported || pendingStart.HasValue || !restart && pulls!=0)return;
            pendingStart=restart;
            Go(Stage.Enter,"等待开场状态载入",90_000);
        }
        private void TryStart()
        {
            if(pendingStart is not { } restart || !DService.Instance().DutyState.IsDutyStarted)return;
            var p=Game.Party();
            if(p.Zone!=Territory || !p.HasLeader)return;
            if(!bound.SameParty(p) || p.Leader!=bound.Leader)
            {Halt("开场名单或队长不符");return;}
            pendingStart=null;
            lastReported=false;
            if(++pulls>3){Halt("本次已尝试三轮，停止重开");return;}
            me.Attempt=pulls;
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            ResetArena();ResetShock();
#endif
#if !BOZJA_CHECKS
            EnsureGrit();
#endif
            Round.Open(Territory,restart,Selected,Now,p,Game.Combat);
            Go(Stage.Enter,"正在前往中央并选中瓦厉斯",35_000);
        }
        internal void Wipe()
        {
            if(!armed || lastReported || step is not (Stage.Center or Stage.Fight or Stage.Enter))return;
            pendingStart=null;Round.Wipe();lastReported=true;
            if(!combat.End()){Halt("团灭后战斗预设归还未确认");return;}
            Go(Stage.Enter,"等待团灭重开",90_000);
#if !BOZJA_CHECKS
            SettleMovement();
#endif
        }
        internal void Complete()
        {
            if(!armed || duty==null || step is not (Stage.Center or Stage.Fight))return;
            Round.Cancel();
            if(!combat.End()){Halt("通关后预设归还未确认");return;}
#if !BOZJA_CHECKS
            if(localRun){localRun=false;duty=null;Finish("本端已通关，请核对奖励后离开副本");return;}
#endif
            duty.Completed();confirmedEnd=true;completed++;
            me.ObserveIdols(null,false); // the victory reward must be read from this character
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            words?.Victory(Now);
#endif
            boxes=new();lastReady=0;
            Go(Stage.Won,"确认通关，等待分配",300_000);
        }
        internal void Zone(uint zone)
        {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if (zone != 0 && zone != Territory) standAsked = 0;
            InvalidateRepair();
            panel.Readable=false;panel.Cancel();
            if(Volatile.Read(ref pending) is { ReviewZone:not null } old)
                Interlocked.CompareExchange(ref pending,null,old);
            if(reviewing!=ReviewKind.None)AbortReview();
#endif
            if(zone==Territory && armed)
            {
                if(step==Stage.Queue)Go(Stage.Enter,"等待开场放行",160_000);
                return;
            }
            pendingStart=null;
            Round.Leave();
            if(!armed)return;
            if(zone!=Territory && step is not (Stage.Exit or Stage.Outside))Halt("区域发生变化");
            else if(zone!=0 && zone!=returnedZone)returnedZone=zone;
        }
        private void TickRun(long now)
        {
            if(step is Stage.Ready)
            {
                if(now>=nextPoll){nextPoll=now+(me.LastSettled>0?90:180);Ready(now);}
                return;
            }
            var zone=DalamudServices.ClientState.TerritoryType;
            var currentJob=InventoryPort.Job;
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(step==Stage.Queue && words is {} signup && !queued && zone!=Territory &&
               now>=nextPoll && (!signup.SentTicket || duty is { AwaitingRegistration:true }))
            {
                bool wanted=me.Has(Signal.WantsRun);
                string? shortage=null;
                if(currentJob==0 || !InventoryPort.Ready(actor) || !RefreshSignupDemand(out shortage) ||
                   wanted && !me.Has(Signal.WantsRun) && !signup.WithdrawDemand())
                {Halt(shortage??"报名资格或背包需求已变化，请核对后重新准备");return;}
            }
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(currentJob==0 && now<deadline && step is (Stage.Won or Stage.Loot))return;
#endif
            if(currentJob==0 && step is Stage.Queue or Stage.Enter or Stage.Exit or Stage.Outside)return;
            if(currentJob!=jobAtStart){Halt("战斗职业已改变");return;}
            // The character has zoned in even when the territory callback is late.
            // Do this before reading peers so a local stop cannot cancel another pull.
            if(step==Stage.Queue && zone==Territory)Go(Stage.Enter,"等待开场放行",160_000);
            if(step is Stage.Enter or Stage.Center or Stage.Fight)
            {
                noPeerSince=0;
                TickCombat(now);
                return;
            }

            if(team is not { } t || duty==null){Halt("本轮队伍信息失效");return;}
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            if(step is (Stage.Won or Stage.Loot) && !TryStandAfterWin(now))return;
#endif
            if(!UsingChannel && step is (Stage.Queue or Stage.Won or Stage.Loot))
            {
                // A peer may have stopped or changed to helper after our last periodic
                // sample. Read the map again on the frame that can send a request.
                if(step==Stage.Queue && now>=nextPoll)
                {
                    Publish(now);
                    if(step!=Stage.Queue)return;
                }
                if(!Consensus(now))
                {
                    if(step==Stage.Queue)readyAt=0;
                    if(step==Stage.Loot){boxes.Withdraw(ref me);lastReady=0;}
                    if(step==Stage.Queue && t.Rows.Any(x=>x.Step==Stage.Finish && x.Round==me.Round &&
                        x.Sequence==me.Sequence && x.LastSettled==me.LastSettled))
                    {Finish("队伍已结束刷取，未继续报名");return;}
                    if(t.Rows.Any(x=>x.Self!=0 && x.Step==Stage.Halt)){Halt("有队员已停止");return;}
                    if(noPeerSince==0)noPeerSince=now;
                    if(now-noPeerSince>(step==Stage.Queue ? 60_000 : 8_000))
                    {Halt("无法确认全队在线");return;}
                    return;
                }
                noPeerSince=0;
            }
            if(step==Stage.Queue)
            {
                if(now<nextPoll)return;
                nextPoll=now+180;
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
                if(words is { } check)
                {
                    if(!check.CheckIn)
                    {
                        Message="等待队员确认参加";
                        if(!bound.IsLeader && InventoryPort.Ready(actor))
                        {
                            if(check.Missing(check.Determined?check.Confirmation:"定",now))
                                MissingReply(check,now,"本轮参加确认不全，未报名");
                            else Post(check,!check.Answered?"应":check.Determined?check.Confirmation:"定",now);
                        }
                        return;
                    }
                    if(!bound.IsLeader && !check.SentTicket)
                    {
                        if(!check.TicketTime(now))return;
                        if(!InventoryPort.Ready(actor) || !InventoryPort.Same(actor) || cancelled ||
                           InventoryPort.Job!=jobAtStart || !bound.SameParty(Game.Party()))
                        {Halt("当前未就绪，未确认报名");return;}
                        Post(check,"票",now);
                        if(!check.SentTicket)return;
                    }
                    if(bound.IsLeader && !queued && !check.CanRegister(now))
                    {
                        if(check.Failed)Halt(check.Error);
                        return;
                    }
                    if(bound.IsLeader && !queued && (!PollChannel(now,finalRead:true) || cancelled))return;
                }
#endif
                if(!UsingChannel && t.Rows.Any(x=>now-x.Stamp>1200))
                {readyAt=0;Message="等待全员刷新报名状态";return;}
                if(!UsingChannel && bound.IsLeader && !queued)
                {
                    if(!Team.CanQueue(bound,t.Rows,now,me.Round,mode,(int)me.Sequence,out var why,submitting:true))
                    {
                        readyAt=0;
                        if(why=="全队已无可刷取的缺件"){Finish(why);Publish(now);}
                        else Message="等待所有队员进入确认阶段";
                        return;
                    }
                    // Require one fresh acknowledgement per member after the entire
                    // team entered Queue, including after temporarily losing a peer.
                    if(readyAt==0 || now-readyAt>1200){readyAt=now;return;}
                    if(t.Rows.Any(x=>x.Stamp<=readyAt))return;
                }
                if(!UsingChannel && !bound.IsLeader && !t.Leader.Has(Signal.QueueSent))
                { Message="等待队长本轮报名回执";return; }
                if(bound.IsLeader && !queued && !PartyJobsMatch(bound,jobsWhenReady))
                {Halt("队员职业有变或队伍信息未就绪，未报名");return;}
                if(cancelled)return;
                var op=bound.IsLeader && !queued?duty.Queue():duty.Accept();
                if(bound.IsLeader && !queued && op is DutyStep.Sent or DutyStep.Observed)
                {
                    queued=true;
                    me.Flags|=Signal.QueueSent;
                    Publish(now);
                }
                if(op==DutyStep.Blocked)Halt(duty.Reason);
                else Message=duty.Reason;
                return;
            }
            if(now<nextPoll)
            {
                if(step==Stage.Loot)
                {
                    duty.SampleVotes();
                    if(duty.Stopped)Halt(duty.Reason);
                }
                return;
            }
            nextPoll=now+175;
            if(step is Stage.Won or Stage.Loot)Collect(now,t,duty);
            else if(step==Stage.Exit)Exit(now,t,duty);
            else if(step==Stage.Outside)Next(now,t);
        }

        // Entry, movement and combat use only this client's own duty, job and target.
        // The normal duty completion callback hands control back to group settlement.
        private void TickCombat(long now)
        {
            if(cancelled){Halt("已中止");return;}
            if(DalamudServices.ClientState.TerritoryType!=Territory)return;
            var finder=OmenTools.OmenService.GameState.ContentFinderCondition;
            if(finder==0 && step==Stage.Enter)return;
            if(finder!=DutyPort.FinderId){Halt("当前任务不是博兹雅堡垒追忆战");return;}
            if(step==Stage.Enter)
            {
                if(pendingStart.HasValue)TryStart();
                if(step!=Stage.Enter || pendingStart.HasValue || lastReported || pulls==0)return;
            }
            if(Round.Active)
            {
                var frame=Game.Sample(Round.State);
                if(!DService.Instance().DutyState.IsDutyStarted)
                {
                    if(Round.State==Phase.Opening) frame=frame with { Ready=false };
                    else if(step!=Stage.Fight){Halt("开场状态中断");return;}
                }
                if(frame.Party.Valid && !bound.SameParty(frame.Party)){Halt("入场名单不匹配");return;}
#if !BOZJA_CHECKS
                // Prevent an existing AI or mixed preset from fighting our first route to center.
                if(step==Stage.Enter && Round.State==Phase.Opening && LocalMovement &&
                   frame.Party.Valid && frame.Ready && frame.Alive && !StartMovement(now))return;
#endif
                Round.Update(now,Selected,frame);
            }
            if(lastPhase!=Round.State)
            {
                lastPhase=Round.State;
                Log($"role={Selected} phase={Round.State} attempt={me.Attempt}");
            }
            if(step==Stage.Enter)
            {
                if(Round.State is Phase.Waiting or Phase.Selected)
                {Go(Stage.Center,"已在场中选中瓦厉斯",30_000);}
                else if(!lastReported && !Round.Active && Round.State!=Phase.Idle)
                {Halt("开场未完成 · "+Round.State);return;}
            }
            if(step==Stage.Center)
            {
                if(cancelled){Halt("已中止");return;}
#if !BOZJA_CHECKS
                if(!StartMovement(now))return;
#endif
                if(!combat.Begin(Selected,config.Preset??"")){Halt(combat.Status);return;}
                Go(Stage.Fight,combat.Status,1_200_000);
            }
            if(step==Stage.Fight)
            {
                if(cancelled){Halt("已中止");return;}
#if !BOZJA_CHECKS || BOZJA_HOST_TEST
                // SwitchToFollow may have cleared our preset before the next verification.
                if(aiLocal && aiStage>=2 && !CheckLocalMovement(now))return;
#endif
                if(combat.AwaitingRaise)
                {
                    var fresh=Game.Sample(Phase.Waiting);
                    if(!fresh.Ready || !fresh.Alive || !fresh.Combat || !fresh.Party.HasLeader ||
                       fresh.Position==default || !float.IsFinite(fresh.Position.LengthSquared()) ||
                       !DService.Instance().DutyState.IsDutyStarted || OmenTools.OmenService.GameState.IsDutyCompleted)return;
                    if(fresh.Party.Zone!=Territory || !bound.SameParty(fresh.Party) || bound.Leader!=fresh.Party.Leader)
                    {Halt("复起时队伍或队长已变化");return;}
#if !BOZJA_CHECKS || BOZJA_HOST_TEST
                    // aiPort watches the provider continuously, including while
                    // the combat preset is released for a dead player.
                    if(!aiWatch || aiPort.Changed || aiOwner!=actor || aiRestoring)
                    {Halt("复起时走位或战斗插件已变化");return;}
#endif
                    if(!Round.ResolveRouteAfterDeath(fresh.Clash))
                    {
                        if(armed && !cancelled && step==Stage.Fight)
                            Message="已复起，等待确认导航空闲，暂不恢复战斗";
                        return;
                    }
                    if(!armed || cancelled || step!=Stage.Fight)return;
                    if(!combat.ResumeAfterDeath(Selected,now))
                    {
                        if(combat.Failed)Halt(combat.Status);
                        return;
                    }
                    Round.ResumeAfterDeath(now,fresh.Clash);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                    ResetArena();ResetShock();
#endif
                }
                combat.Tick();
                if(lastCombat!=combat.Status)
                {
                    lastCombat=combat.Status;
                    Log($"combat={lastCombat} focus={combat.LastTarget}");
                }
                Message=combat.Status+" · "+Round.State;
                if(combat.Failed){Halt(combat.Status);return;}
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                TickShock(now);
                TickArena(now);
                if(routeSummary.Length!=0)Message+=" · "+routeSummary;
#endif
            }
        }

        private void Collect(long now, Team group, DutyPort port)
        {
            boxes.Withdraw(ref me);
            if(!confirmedEnd || !UsingChannel && !Consensus(now)){lastReady=0;return;}
            if(step==Stage.Won)
            {
                if(!UsingChannel && group.Rows.Any(x=>x.Step is not (Stage.Won or Stage.Loot)))return;
                var startBags=new InventoryView(actor);
                try { InventoryPort.Read(startBags,countsOnly:true); }
                catch(InvalidOperationException){Message="等待确认开箱前背包";return;}
                if(beforeDuty is not { } before || before.Character!=actor || before.Job!=startBags.Job)
                {Halt("开箱前角色或职业已变化");return;}
                me.ObserveIdols(startBags.Bag.GetValueOrDefault(BozjaLoot.Idol),true);
                if(ReferenceEquals(View,before))before.Seal(me.Round,me.Sequence);
                beforeDuty=startBags;
                port.WatchDrops();
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
                if(words!=null)allowOpen=now+500;
#endif
                Go(Stage.Loot,"正在确认通关宝箱",300_000);
                Publish(now);
                return;
            }
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(words is { } ready && !CanCollect(ready,now))return;
#endif
            if(!UsingChannel && group.Rows.Any(x=>x.Step==Stage.Won)){lastReady=0;Message="等待全员确认开箱前背包";return;}
            var chest=port.OpenChest();
            if(chest==DutyStep.Blocked){Halt(port.Reason);return;}
            var list=port.ReadLoot();
            if(list==null){lastReady=0;if(port.Stopped)Halt(port.Reason);return;}
            if(!boxes.Observe(list,ref me)){Halt(boxes.Reason);return;}
            Message=port.Reason;
            if(port.SawCoffer)me.Flags|=Signal.CofferSeen;
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(words is {Open:false} run && !bound.IsLeader && port.SawCoffer &&
                list.Any(d=>d.Valid && d.IsCoffer && !d.Awarded))run.ObserveChest(now);
#endif
            var outstanding=list.Where(x=>!x.Awarded).OrderBy(x=>x.ChestId).ThenBy(x=>x.Index).ToArray();
            if(chest==DutyStep.Observed && port.SawCoffer && outstanding.Length==0)
            {
                if(beforeDuty is not { } baseline || baseline.Character!=actor)
                {Halt("缺少投点前本人的背包快照");return;}
                var bags=new InventoryView(actor);
                try { InventoryPort.Read(bags,countsOnly:true); }
                catch(InvalidOperationException){lastReady=0;Message="等待读取本人的背包";return;}
                me.ObserveIdols(bags.Bag.GetValueOrDefault(BozjaLoot.Idol),true);
                boxes.RecallPass(port.ObservedVote);
                if(!boxes.Prove(baseline.Bag,bags.Bag,ref me))
                {lastReady=0;Message=boxes.Reason;return;}
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
                if(words is {} settle){ReportChannel(settle,port,now);return;}
#endif
                int skip=BoxLedger.NoDemand(group.Rows);
                if(!boxes.Agreed(group.Rows,now,skip,out string summary))
                {
                    lastReady=0;
                    if(boxes.PassExpired)Halt(summary+"，无法证明全员放弃，已停止自动退本，请核对");
                    else Message=summary;
                    return;
                }
                if(!port.VerifyNoDemand(skip)){Halt(port.Reason);return;}
                // Preserve Held as the original mask. Only proven awards eligible
                // for automatic opening can reduce the projected equipment gap.
                if(mode==Mode.Farm && config.OpenCoffers && !Helping && !me.Has(Signal.LastRun) &&
                    !group.Rows.Any(x=>x.Has(Signal.LastRun)))
                    me.UsableHeld=(int)me.Item & me.WantedBoxes;
                Message=summary;
                me.Flags|=Signal.ReadyToExit;
                if(group.Rows.All(x=>x.Has(Signal.ReadyToExit) && x.Step is Stage.Loot or Stage.Exit or Stage.Outside))
                {
                    if(lastReady==0)lastReady=now;
                    if(now-lastReady>=750){Log(summary,true);Go(Stage.Exit,"全员已核对分配，正在退出",60_000);Publish(now);}
                }
                else lastReady=0;
                return;
            }
            lastReady=0;
#if !BOZJA_CHECKS || BOZJA_BALANCE
            if(!UsingChannel && boxes.WaitForBallot(group.Rows,ref me,now))
            { Message="核对全队箱子与个人雕像缺口";return; }
            // Handle our own recommendations first, so waiting on a peer's roll
            // can never prevent that peer from seeing our positive receipt.
            if(!UsingChannel && outstanding.Any(boxes.Recommended))
                outstanding=outstanding.OrderByDescending(boxes.Recommended).ToArray();
#endif
            foreach(var x in outstanding)
            {
                if(!x.IsCoffer){Message="等待处理其他战利品";continue;}
                if(x.Rolled || x.LocalVote!=null)continue;
                int bit=1<<(int)(x.ItemId-30137);
                bool wanted=(me.WantedBoxes&bit)!=0 && (me.Held&bit)==0;
#if !BOZJA_CHECKS || BOZJA_BALANCE
                bool yielding=false;
#endif
                if(me.Mode==Mode.Farm && me.Has(Signal.InventoryKnown) && me.Missing==0 &&
                    (me.MissingParts&FarmTiming.Present)!=0)wanted=false;
                if(wanted)
                {
                    var live=new InventoryView(actor);
                    try { InventoryPort.Read(live,countsOnly:true); }
                    catch(InvalidOperationException){ Message="等待背包结算";return; }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                    if(me.Has(SettleInvite) && !SettleInventoryMatches(live))
                    {Halt("投点前装备或收集目标已变化，请手动分配");return;}
#endif
                    if(live.Bag.GetValueOrDefault(x.ItemId)>0)wanted=false;
#if !BOZJA_CHECKS || BOZJA_BALANCE
                    if(wanted && !UsingChannel)
                    {
                        var policy=boxes.Defer(x,group.Rows,now);
                        if(policy==BoxLedger.Ballot.Wait)
                        { Message="等候获选队员的实际投点回执";continue; }
                        if(policy==BoxLedger.Ballot.Yield)
                        {
                            yielding=true;
                            wanted=false;
                        }
                    }
#endif
                    if(wanted && live.BagFree<=reserve+outstanding.Count(y=>y.LocalVote is DutyVote.Need or DutyVote.Greed))
                    {Message="背包空位不足，请先整理";continue;}
                }
                DutyVote vote=!wanted?DutyVote.Pass:x.CanNeed?DutyVote.Need:x.CanGreed?DutyVote.Greed:DutyVote.Pass;
                if(!x.Allows(vote))continue;
                var op=port.Roll(x,vote);
                Message=port.Reason;
                if(op==DutyStep.Sent)
                {
#if !BOZJA_CHECKS || BOZJA_BALANCE
                    if(yielding)Log($"个人雕像补缺 · 队友已实际投点，已提交让出 chest={x.ChestId} index={x.Index} item={x.ItemId}");
#endif
                    Log($"roll={port.Reason} chest={x.ChestId} index={x.Index} item={x.ItemId}");
                    port.SampleVotes();
                    if(port.Stopped)Halt(port.Reason);
                }
                if(op==DutyStep.Blocked)Halt(port.Reason);
                return;
            }
        }

        private void Exit(long now,Team group,DutyPort port)
        {
            if(!port.Leaving)
            {
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
                if(words is {} exit)
                {
                    if(!CheckChannelExit(exit,port,now))return;
                }
                else
#endif
                {
                    int skip=BoxLedger.NoDemand(group.Rows);
                    if(!Consensus(now) || !group.Rows.All(p=>p.Has(Signal.ReadyToExit)) ||
                        !boxes.Agreed(group.Rows,now,skip,out _))
                    {Message="等待全员重新确认后退出";return;}
                }
                if(beforeDuty is not { } baseline || baseline.Character!=actor)
                {Halt("退出前缺少本人背包快照");return;}
                var live=new InventoryView(actor);
                try { InventoryPort.Read(live,countsOnly:true); }
                catch(InvalidOperationException){Halt("退出前本人背包无法确认");return;}
                me.ObserveIdols(live.Bag.GetValueOrDefault(BozjaLoot.Idol),true);
                var current=me;
                if(!boxes.Prove(baseline.Bag,live.Bag,ref current) ||
                    current.Item!=me.Item || current.Index!=me.Index || current.Chest!=me.Chest)
                {Halt("退出前本人装备箱数量发生变化");return;}
                // Clear before Leave: the territory callback can precede its readback.
                returnedZone=0;
            }
            var result=port.Leave(boxes.Count);
            Message=port.Reason;
            if(result==DutyStep.Blocked){Halt(port.Reason);return;}
            if(result!=DutyStep.Observed || DalamudServices.ClientState.TerritoryType==Territory)return;
            me.Flags|=Signal.Settled;
            lastReady=0;
            waitAfterExit=now+1600;
            Go(Stage.Outside,"已出本，等待全员并核对掉落",90_000);
            Publish(now);
        }
        private void Next(long now,Team group)
        {
            // Leave already verified an idle queue and a live character. Retain
            // the previous grace period when the territory event has not arrived.
            uint zone=DalamudServices.ClientState.TerritoryType;
            bool early=now<waitAfterExit;
            if(zone is 0 or Territory || early && returnedZone!=zone || !InventoryPort.Ready(actor))return;
            var p=Game.Party();
            if(!p.Valid || !p.HasLeader || p.Zone!=zone)return;
            if(!bound.SameParty(p) || bound.Leader!=p.Leader)
            {
                if(!early)Halt("出本后队伍已变化");
                return;
            }
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(words is {} returning && !ReturnChannel(returning,now))return;
#endif
            if(!UsingChannel)
            {
            if(!group.Complete || epochs.Length!=group.Rows.Length)return;
            for(int i=0;i<group.Rows.Length;i++)
            {
                var peer=group.Rows[i];
                if(!peer.Current(now) || peer.Zone is 0 or Territory)return;
                if(peer.Generation!=epochs[i] || peer.Step is Stage.Off or Stage.Halt)
                {Halt("出本后队员已停止或重载");return;}
                if(peer.Sequence==me.Sequence && peer.Round==me.Round &&
                    peer.Step==Stage.Outside && peer.Has(Signal.Settled))continue;
                if(peer.Sequence==me.Sequence+1 && peer.LastSettled==me.Round &&
                    peer.Step is Stage.Inspect or Stage.Ready or Stage.Finish)continue;
                return;
            }
            if(early)
            {
                // Do not promote the first all-settled sample. Each peer must
                // publish after that sample, including after a busy team gate.
                if(lastReady==0){lastReady=now;return;}
                if(group.Rows.Any(peer=>peer.Stamp<=lastReady))return;
            }
            }
            try { InventoryPort.Read(new InventoryView(actor),countsOnly:true); }
            catch(InvalidOperationException){Message="等待背包和兵装库载入";return;}
            afterRun=true;
            bool last=me.Has(Signal.LastRun) || !UsingChannel && group.Rows.Any(x=>x.Has(Signal.LastRun) &&
                (x.Sequence==me.Sequence && x.Round==me.Round || x.Sequence==me.Sequence+1 && x.LastSettled==me.Round));
            me=new Signal{Sequence=me.Sequence+1,LastSettled=me.Round,Held=me.Held,Flags=(last?Signal.LastRun:0) | (me.Flags&Signal.Helper),
                Round=p.IsLeader?Random.Shared.NextInt64(1,long.MaxValue):0};
            settledEpochs=epochs;epochs=[];duty=null;queued=false;confirmedEnd=false;lastReady=noPeerSince=pulls=0;
            Round.Leave();
#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BZ_CHANNEL
            if(UsingChannel)
            {
                if(words?.AtCap==true)limit=Math.Min(limit,completed);
                if(last || mode==Mode.Once || completed>=limit)StopChannel();
                else if(!StartChannel(p))return;
            }
#endif
            BeginScan(afterSettlement:true);
        }
    }

    // The panel invokes Session.Command directly after a local choice. Slash
    // commands may never grant spending or override the saved inventory limits.
    public override bool TryHandleCommand(string arguments)
    {
        if(session is not {} owner || string.IsNullOrWhiteSpace(arguments))return false;
        var action=arguments.Trim().ToLowerInvariant();
        return action is ("status" or "scan" or "stop" or "last" or "debug on" or "debug off" or
            "catch" or "damage" or "clear" or "worker on" or "worker off" or "once" or "farm" or "open")
            && owner.Command(action);
    }
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
    private Session.MovementReview? movementNotice;
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    private string repairNotice="";
#endif
    protected override bool OnInterruptAutomation()=>session?.Interrupt("Omni 中断")??false;
    protected override void OnStart(FeatureLifetime activation)
    {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        DebugOutput.Set(false);
        RegisterStockWindow(activation);
#endif
        config.MigrateReserve();
        var s=session=new Session(config);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        s.InheritRepairNotice(repairNotice);
#endif
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
        s.InheritMovementNotice(movementNotice);
#endif
        var duty=DService.Instance().DutyState;
        var client=DalamudServices.ClientState;
        var framework=DalamudServices.Framework;
        void HandleException(Exception ex)
        {
            DebugOutput.Warn(ex,"[BozjaDuo] "+Revision);
            s.Halt("执行失败 · "+ex.GetType().Name);
        }
        void Start(IDutyStateEventArgs args)
        {
            if(!activation.IsStopping && args.TerritoryType.RowId==Territory)
                try{s.Start(false);} catch(Exception ex){HandleException(ex);}
        }
        void Restart(IDutyStateEventArgs args)
        {
            if(!activation.IsStopping && args.TerritoryType.RowId==Territory)
                try{s.Start(true);} catch(Exception ex){HandleException(ex);}
        }
        void Wipe(IDutyStateEventArgs args)
        {
            if(!activation.IsStopping && args.TerritoryType.RowId==Territory)
                try{s.Wipe();} catch(Exception ex){HandleException(ex);}
        }
        void Complete(IDutyStateEventArgs args)
        {
            if(!activation.IsStopping && args.TerritoryType.RowId==Territory)
                try{s.Complete();} catch(Exception ex){HandleException(ex);}
        }
        int reset=0;
        void LoggedOut(int type,int code)
        {
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
            s.RevokeMovementLogin();
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            s.RevokeRepairLogin();
#endif
            if(activation.IsStopping)return;
            s.Interrupt("角色登出");
            Interlocked.Exchange(ref reset,1);
        }
        void Changed(uint zone){if(!activation.IsStopping)s.Zone(zone);}
        void Update(IFramework _)
        {
            if(activation.IsStopping)return;
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
            if(s.MovementOwnerChanged)LoggedOut(0,0);
#endif
            if(Interlocked.Exchange(ref reset,0)!=0)
            {
                try
                {
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                    s.DropRepair();
                    s.ParkReviews();
#endif
                    s.Shutdown();s.SettleMovement(true);
                }
                catch(Exception ex){DebugOutput.Warn(ex,"[BozjaDuo] 登出清理待核对");}
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
                s.AbandonMovement();
                movementNotice=s.ExportMovementReview();
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                var previousSession=s;
                repairNotice=s.RepairReturnNotice;
#endif
                s=session=new Session(config);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                s.ShareReviewsFrom(previousSession);
                s.InheritRepairNotice(repairNotice);
#endif
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
                s.InheritMovementNotice(movementNotice);
#endif
                return;
            }
            if(!client.IsLoggedIn)
            {
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
                if(s.WatchingMovement
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                    || s.HasRepairLease
#endif
                    )LoggedOut(0,0);
#endif
                return;
            }
            try{s.Update();s.SettleMovement();}
            catch(Exception ex){HandleException(ex);}
        }
        bool closed=false,watchLogout=false;
        void Close(){ if(!closed){closed=true;s.Shutdown(drainInventory:true);s.SettleMovement(true);} }
        async ValueTask Settle()
        {
            // Old activation only. One outstanding equip/use may settle over several frames.
            // Never cross a character change or issue another box use during cleanup.
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(37));
            var token = stop.Token;
            bool Available() => !token.IsCancellationRequested &&
                !framework.IsFrameworkUnloading && !DalamudServices.IsUnloading;
            void Tick()
            {
                if (!Available()) return;
                if (!closed) Close();
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
                else if (s.SettlingMovement) s.SettleMovement(true);
#endif
                if (s.SettlingInventory) s.SettleInventory();
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                if (s.DrainingRepair) s.PollRepair();
#endif
            }
            try
            {
                while (Available() && (!closed || s.SettlingInventory
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
                    || s.SettlingMovement
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                    || s.DrainingRepair
#endif
                    ))
                    await framework.RunOnTick(Tick,TimeSpan.Zero,1,token).WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!Available()) { }
            finally
            {
                if(watchLogout)client.Logout-=LoggedOut;
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
                s.AbandonMovement();
                movementNotice=s.ExportMovementReview();
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                repairNotice=s.RepairReturnNotice;
#endif
                s.ReportInventory();
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                s.ReportRepair();
#endif
            }
        }
        activation.OnStopping(()=>
        {
            framework.Update-=Update;
            client.TerritoryChanged-=Changed;
#if !BOZJA_CHECKS || BOZJA_HOST_TEST || BZ_BMR_HOST
            // Keep only login revocation alive during asynchronous BMR cleanup.
            watchLogout=s.WatchingMovement;
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            // An in-flight enable can still require a return during drain.
            watchLogout|=s.HasRepairLease;
#endif
            if(!watchLogout)client.Logout-=LoggedOut;
            duty.DutyStarted-=Start;
            duty.DutyRecommenced-=Restart;
            duty.DutyWiped-=Wipe;
            duty.DutyCompleted-=Complete;
            s.Interrupt("模块停用");
            if(framework.IsInFrameworkUpdateThread)Close();
        });
        activation.AddAsync(Settle);
        duty.DutyStarted+=Start;
        duty.DutyRecommenced+=Restart;
        duty.DutyWiped+=Wipe;
        duty.DutyCompleted+=Complete;
        client.TerritoryChanged+=Changed;
        client.Logout+=LoggedOut;
        framework.Update+=Update;
        DebugOutput.Info($"[BozjaDuo {Revision}] loaded pid={Environment.ProcessId} mvid={typeof(BozjaDuo).Module.ModuleVersionId}");
    }
    protected override void OnStop(){session=null;}

    // All calls are through the public BMR interfaces. The rotation belongs to CombatController.
    private sealed partial class Session
    {
        private readonly CombatGame aiPort = new();
        private bool localRun, aiWatch, aiStarted, aiOn, aiSavedShow, aiSavedActions, aiSavedMovement;
        private bool temporaryShow, temporaryActions, temporaryMovement;
        private bool aiLocal, aiSuspended, aiRestoring;
        private bool aiExternal,aiStandalone;
        private volatile bool movementRevoked;
        private bool? restoreAi;
        private bool restoreSent,forwardSeen;
        private int restoreAttempts,settingAttempts;
        private long restoreDeadline,restoreNext;
        private string? restoreIssue;
        // Only immutable recovery facts cross activations. Neither a provider nor
        // authority to send a command is carried to another login.
        internal sealed record MovementReview(ulong Owner,string Issue,bool? Show=null,bool? Actions=null,
            bool? Movement=null,bool? Ai=null,bool CheckPreset=false,string? Preset=null,bool Hidden=false);
        private sealed record MovementCheck(MovementReview Review,long Queued);
        private volatile MovementReview? movementReview;
        private MovementCheck? movementCheck;
        private volatile string reviewHint="";
        private long aiVerifiedUntil,providerSampleAt;
        private volatile bool noProvider;
        private bool aiReturned;
        internal bool WatchingMovement=>aiWatch;
        internal bool MovementOwnerChanged=>aiWatch && DalamudServices.PlayerState.IsLoaded &&
            DalamudServices.PlayerState.ContentId!=0 && DalamudServices.PlayerState.ContentId!=aiOwner;
        internal bool SettlingMovement=>aiWatch && aiRestoring;
        internal bool MovementBlocksStart=>SettlingMovement || !aiWatch &&
            (combat.PendingRelease || movementReview!=null && !(noProvider && WantsStandalone));
        internal string MovementNotice=>SettlingMovement?"正在核对 BMR 走位、输出预设和原设置。":
            movementReview is {} pendingReview ?
                pendingReview.Owner!=actor?"上个角色的 BMR 设置待核对。请切回原角色手动恢复。":
                reviewHint.Length!=0?reviewHint:"请手动恢复 BMR 的"+pendingReview.Issue+"，再点核对。":
            !aiWatch && combat.PendingRelease?"请核对 BMR 战斗预设和默认预设可见性。":"";
        internal void InheritMovementNotice(MovementReview? prior)=>movementReview=prior;
        internal MovementReview? ExportMovementReview()
        {
            CaptureMovementRelease();
            return movementReview;
        }
        internal bool CanDismissMovementNotice=>movementReview is {} review && !movementRevoked &&
            review.Owner==Volatile.Read(ref actor) && !aiWatch && !combat.Running &&
            Volatile.Read(ref movementCheck)==null;
        internal void DismissMovementNotice()
        {
            // The settings callback only queues a request. No game or BMR access here.
            if(movementReview is {} review && CanDismissMovementNotice)
                Interlocked.CompareExchange(ref movementCheck,new MovementCheck(review,Now),null);
        }
        private void CaptureMovementRelease()
        {
            if(aiWatch || combat.DetachMovementRelease() is not {} release)return;
            var review=movementReview??new MovementReview(release.Owner,"战斗预设或默认预设可见性");
            movementReview=review with { CheckPreset=release.CheckPreset || review.CheckPreset,
                Preset=release.CheckPreset?release.Preset:review.Preset,Hidden=release.Hidden || review.Hidden };
        }
        private bool ReviewOwner(ulong owner)=>!movementRevoked && !aiWatch && owner!=0 && actor==owner &&
            !combat.Running && !DalamudServices.IsUnloading && !DalamudServices.Framework.IsFrameworkUnloading &&
            DalamudServices.ClientState.IsLoggedIn && InventoryPort.Same(owner);
        private void PollMovementReview()
        {
            CaptureMovementRelease();
            var req=Interlocked.Exchange(ref movementCheck,null);
            if(movementReview is not {} review)return;
            if(Now>=providerSampleAt)
            {
                providerSampleAt=Now+500;
                noProvider=WithoutProvider();
            }
            try
            {
                if(aiVerifiedUntil!=0)
                {
                    // Invalidate the short-lived proof if the visible state, provider
                    // or login changes between the two confirmations.
                    if(Now>aiVerifiedUntil || !ReviewOwner(review.Owner) || !aiPort.ExclusiveProvider() ||
                        ReadAiIndicator(AiDisplay()) is bool observed && observed!=review.Ai)
                    {
                        aiVerifiedUntil=0;
                        reviewHint="请重新显示 BMR 状态栏并核对 AI。";
                    }
                }
                if(req==null || !ReferenceEquals(review,req.Review) || Now-req.Queued is <0 or >3000 ||
                    !ReviewOwner(review.Owner))return;
                reviewHint="请确认原角色已登录，且只加载了一个 BossModReborn。";
                if(!aiPort.ExclusiveProvider())return;
                static string Toggle(bool value)=>value?"开启":"关闭";
                if(review.Movement is bool move && AiSetting("ForbidMovement")!=move)
                {reviewHint="请在 BMR "+Toggle(move)+"“禁止移动”，再核对。";return;}
                if(review.Actions is bool actions && AiSetting("ForbidActions")!=actions)
                {reviewHint="请在 BMR "+Toggle(actions)+"“禁止动作”，再核对。";return;}
                if((review.CheckPreset || review.Hidden) &&
                    !combat.ReadReleasedOutput(review.Owner,review.CheckPreset,review.Preset,review.Hidden))
                {
                    reviewHint="请在 BMR "+(review.CheckPreset?(review.Preset==null?"停用临时预设":"选回原预设“"+review.Preset+"”"):"")+
                        (review.CheckPreset && review.Hidden?"，并":"")+(review.Hidden?"隐藏默认预设":"")+"，再核对。";
                    return;
                }
                if(!ReviewOwner(review.Owner))return;
                bool shown=review.Show.HasValue || review.Ai.HasValue ? AiSetting("ShowDTR") : false;
                if(review.Ai is bool ai)
                {
                    // A hidden DTR is not an AI receipt. If it was originally hidden,
                    // accept a second click only shortly after a visible matched reading.
                    if(shown)aiVerifiedUntil=ReadAiIndicator(AiDisplay())==ai?Now+30000:0;
                    if(aiVerifiedUntil==0 || Now>aiVerifiedUntil)
                    {reviewHint="请临时显示 BMR 状态栏并"+Toggle(ai)+" AI，等状态更新后再核对。";return;}
                }
                if(review.Show is bool show && show!=shown)
                {
                    reviewHint=review.Ai.HasValue && !show?"AI 已核对，请在 30 秒内关闭 BMR 状态栏显示并再次核对。":
                        "请在 BMR "+Toggle(show)+"状态栏显示，再核对。";
                    return;
                }
                if(!aiPort.ExclusiveProvider() || !ReviewOwner(review.Owner))return;
                movementReview=null;reviewHint="";aiVerifiedUntil=providerSampleAt=0;noProvider=false;
                Log("BMR 原设置已核对，未发送切换命令");
            }
            catch(Exception ex)
            {
                aiVerifiedUntil=0;
                reviewHint="BMR 状态读取失败，请检查插件和原设置后再次核对。";
                Log(reviewHint+ex.Message);
            }
        }
        internal void RevokeMovementLogin()
        {
            movementRevoked=true;
            combat.RevokeLogin();
        }
        private bool SameMovementLogin()=>!movementRevoked && aiOwner!=0 && aiOwner==actor &&
            DalamudServices.ClientState.IsLoggedIn && DalamudServices.PlayerState.IsLoaded &&
            DalamudServices.PlayerState.ContentId==aiOwner && !DalamudServices.IsUnloading &&
            !DalamudServices.Framework.IsFrameworkUnloading;
        private bool CanWriteMovement()=>SameMovementLogin() && InventoryPort.Same(aiOwner) &&
            !aiPort.Changed && aiPort.ExclusiveProvider() && !aiPort.Changed && SameMovementLogin();
        private void DemandMovement()
        {
            if(!CanWriteMovement())throw new InvalidOperationException("角色、登录或战斗插件已变化");
        }
        private bool ChangeSetting(string key,bool value)
        {
            DemandMovement();
            return AiSetting(key,value);
        }
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
        private bool ExternalSource=>combat.ExternalRotation;
        private bool WantsStandalone=>ExternalRotation && ConfiguredMovement;
        private bool WithoutProvider()
        {
            try{return aiPort.NoMovementProvider();}
            catch{return false;}
        }
#else
        private bool ExternalSource=>false;
        private bool WantsStandalone=>false;
        private bool WithoutProvider()=>false;
#endif
        private bool MovementReady(bool? standalone=null)
        {
            if(aiWatch)return !aiRestoring;
            if(combat.PendingRelease)return false;
            if(movementReview==null)return true;
            noProvider=WithoutProvider();
            if(noProvider)aiVerifiedUntil=0;
            return noProvider && (standalone??WantsStandalone);
        }
        private ulong aiOwner;
        private long aiSince, aiNext, aiRetryOff;
        private string? priorRotation,priorDefinition;
        private int aiStage;
        // Stage 3 is reserved for legacy diagnostics. Local movement never hands off to BMR.
        private const int BmrMovement=3;
        private bool? chosenMovement;
        private bool LocalMovement=>chosenMovement??config.Move(actor);

        private static bool AiSetting(string key, bool? value=null)
        {
            var api=DalamudServices.PluginInterface.GetIpcSubscriber<List<string>,bool,List<string>>("BossMod.Configuration");
            if(value.HasValue)
                api.InvokeFunc(["AIConfig",key,value.Value?"true":"false"],false);
            var reply=api.InvokeFunc(["AIConfig",key],false);
            if(reply is not [var raw] || !bool.TryParse(raw,out bool current) || value.HasValue && current!=value)
                throw new InvalidOperationException("AIConfig."+key);
            return current;
        }
        private static string AiDisplay()
        {
            var entry=DService.Instance().DTRBar.Entries.FirstOrDefault(e=>e.Title=="bmr-ai" && e.Shown);
            return entry?.Text?.TextValue??"";
        }
        private void AiReport()
        {
            try
            {
                if(!aiPort.ExclusiveProvider()){Log("未确认独立的 BossModReborn 实例",true);return;}
                if(aiExternal || ExternalSource)
                {
                    Log($"BMR [{AiDisplay()}] 走位允许={!AiSetting("ForbidMovement")} 输出由玩家管理",true);
                    return;
                }
                Log($"BMR [{AiDisplay()}] 走位允许={!AiSetting("ForbidMovement")} AI独立走位={AiSetting("ForbidActions")} " +
                    $"导航={aiPort.Movement("BossMod.AI.IsNavigating")} 输出={aiPort.Active()??"未启用"} 强制停用={aiPort.ForcedOff()}",true);
            }
            catch(Exception e){Log("AI 状态未核实 "+e.Message,true);}
        }

        // Called only at the center with the local player's target already checked.
        private bool StartMovement(long now)
        {
            try
            {
                if(aiRestoring)return false;
                if(!MovementReady(ExternalSource && LocalMovement)){Halt(MovementNotice);return false;}
                if(movementRevoked || !armed || cancelled || !DalamudServices.ClientState.IsLoggedIn ||
                    !InventoryPort.Same(actor) || InventoryPort.Job!=jobAtStart)
                    throw new InvalidOperationException("走位启动前角色、职业或授权已变化");
                if(!aiWatch)aiExternal=ExternalSource;
                if(aiStandalone)return CheckLocalMovement(now,true);
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
                if(!aiWatch && aiExternal && LocalMovement && aiPort.NoMovementProvider())
                {
                    // Watch Dalamud's provider list only. No BMR IPC, DTR or command is needed.
                    aiPort.Watch(true);aiWatch=true;aiStandalone=true;aiLocal=true;aiOwner=actor;
                    if(aiPort.Changed || !aiPort.NoMovementProvider() || !InventoryPort.Same(actor) || cancelled)
                        throw new InvalidOperationException("接管时角色或走位插件变化");
                    aiStage=2;
                    Log("本模块走位，外置输出，未加载 BMR");
                    return true;
                }
#endif
                // A provider may have appeared after the standalone preflight.
                if(!aiWatch && movementReview!=null){Halt(MovementNotice);return false;}
                if(!aiPort.ExclusiveProvider() || !aiExternal && aiPort.ForcedOff())throw new InvalidOperationException("检查战斗插件和强制停用状态");
                if(!aiWatch)
                {
                    aiPort.Watch(true);aiWatch=true;aiSince=now;aiRetryOff=0;
                    aiLocal=LocalMovement;aiOwner=actor;
                    aiSavedShow=AiSetting("ShowDTR");
                    aiSavedActions=AiSetting("ForbidActions");
                    aiSavedMovement=AiSetting("ForbidMovement");
                    if(!aiSavedShow){temporaryShow=true;ChangeSetting("ShowDTR",true);}
                    aiNext=now+80;
                    return false;
                }
                if(aiPort.Changed || !SameMovementLogin())throw new InvalidOperationException("角色或战斗插件已变化，或仍在归还 AI");
                if(aiLocal && aiStage>=2)return CheckLocalMovement(now,true);
                if(!armed || cancelled || !InventoryPort.Same(actor) || InventoryPort.Job!=jobAtStart)
                    throw new InvalidOperationException("走位确认时角色、职业或授权已变化");
                if(now<aiNext && !(aiLocal && aiStage==1))return false;
                var display=AiDisplay();
                var on=ReadAiIndicator(display);
                // An overloaded frame can arrive late with a valid receipt. Read that first.
                bool Waiting()
                {
                    if(now-aiSince>(aiRetryOff<0?450:5000))
                        throw new InvalidOperationException("等待走位确认超时 · "+display);
                    return false;
                }
                if(on==null)return Waiting();
                if(aiStage==0)
                {
                    if(cancelled)return false;
                    priorRotation=aiExternal?null:aiPort.Active();
                    if(priorRotation!=null && string.IsNullOrWhiteSpace(priorRotation))throw new InvalidOperationException("已有特殊战斗预设");
                    if(aiLocal)
                    {
                        if(!aiExternal && !combat.ReserveOutput(config.Preset??"",priorRotation,actor,out var why))
                        {
                            throw new InvalidOperationException(why.Length!=0?why:"原有预设无法临时保留");
                        }
                        if(ReadAiIndicator(display)==true)SwitchLocalAi(false,priorRotation);
                        else if(priorRotation!=null)
                        {
                            if(aiPort.Changed || aiPort.Active()!=priorRotation || aiPort.ForcedOff() || !CanWriteMovement() ||
                               !aiPort.Clear() || aiPort.Active()!=null)
                                throw new InvalidOperationException("临时暂停玩家预设未确认");
                        }
                        aiStage=1;aiNext=now+140;return false;
                    }
                    if(priorRotation!=null && on==false)
                        priorDefinition=aiPort.Preset(priorRotation)??throw new InvalidOperationException("原有预设内容无法核实");
                    if(!aiSavedActions){temporaryActions=true;ChangeSetting("ForbidActions",true);}
                    if(aiSavedMovement){temporaryMovement=true;ChangeSetting("ForbidMovement",false);}
                    if(ReadAiIndicator(display)==false)
                    {
                        if(!SendAi(true,priorRotation))throw new InvalidOperationException("未受理 /bmrai on");
                        aiStarted=true;
                        PreserveRotation(priorRotation);
                    }
                    Log($"已在场中选中瓦厉斯，AI 初始={display} 新启用={aiStarted} 预设={(aiExternal?"外置输出":priorRotation??"空")}");
                    aiStage=1;aiNext=now+140;return false;
                }
                if(aiLocal)
                {
                    if(on==true)
                    {
                        if(now-aiSince<=5000 || aiRetryOff<0 || !aiSuspended || priorRotation!=null)
                            return Waiting();
                        // Still showing the original ON. Allow the DTR one update after a stall.
                        // Never resend after seeing OFF, after handoff, or against a player preset.
                        if(aiRetryOff==0){aiRetryOff=now+100;return false;}
                        if(now<aiRetryOff)return false;
                        if(now-aiRetryOff>400 || step is not (Stage.Enter or Stage.Center) ||
                           DalamudServices.ClientState.TerritoryType!=Territory ||
                           OmenTools.OmenService.GameState.ContentFinderCondition!=DutyPort.FinderId ||
                           OmenTools.OmenService.GameState.IsDutyCompleted ||
                           !AiSetting("ShowDTR") || AiSetting("ForbidActions")!=aiSavedActions ||
                           AiSetting("ForbidMovement")!=aiSavedMovement || aiPort.Active()!=null ||
                           aiPort.ForcedOff() || aiPort.Changed || !aiPort.ExclusiveProvider() ||
                           !armed || cancelled || !InventoryPort.Same(aiOwner) || InventoryPort.Job!=jobAtStart ||
                           ReadAiIndicator(AiDisplay())!=true)
                            throw new InvalidOperationException("走位确认状态已变化，未重试关闭 AI");
                        aiRetryOff=-1;aiSince=now;
                        SwitchLocalAi(false,null);
                        Log("BMR AI 仍显示开启，已单次重试临时关闭，等待实际回读",true);
                        return false;
                    }
                    if(!aiExternal && aiPort.Active()!=null)throw new InvalidOperationException("BMR 预设已由玩家切换");
                    aiStage=2;
                    Log($"已确认 [{display}]，本模块走位，{(aiExternal?"外置输出":"保留 BMR 输出")}，临时关闭={aiSuspended}");
                    return true;
                }
                if(on!=true || !AiSetting("ForbidActions") || AiSetting("ForbidMovement"))return Waiting();
                if(!aiExternal && aiPort.Active()!=priorRotation)throw new InvalidOperationException("玩家预设有变化");
                aiOn=true;
                // Keep the indicator visible until the return command has its own receipt.
                if(temporaryShow && !aiStarted){if(AiSetting("ShowDTR"))ChangeSetting("ShowDTR",false);temporaryShow=false;}
                Log($"已确认 [{display}]，允许移动，输出独立");
                return true;
            }
            catch(Exception ex){Halt("BossModReborn 走位未确认 · "+ex.Message);return false;}
        }
        private bool CheckLocalMovement(long now,bool opening=false)
        {
            try
            {
                if(cancelled || !SameMovementLogin() || aiPort.Changed)throw new InvalidOperationException("已中止或战斗插件已更换");
                if(aiStandalone)
                {
                    if(!aiExternal || !aiLocal || aiStage!=2 || aiRestoring || aiOwner!=actor ||
                        !InventoryPort.Same(actor))throw new InvalidOperationException("内置走位归属变化");
                    return true;
                }
                var on=ReadAiIndicator(AiDisplay());
                if(aiStage==2 && on==false)return true;
                if(on==true)
                {
                    // Another owner started AI. Never grant it movement or issue a second toggle.
                    aiSuspended=false;
                    throw new InvalidOperationException("检测到 BMR AI 已开启，请关闭后再接手战斗");
                }
                throw new InvalidOperationException("无法确认 BMR AI 已关闭，请核对走位设置");
            }
            catch(Exception ex){Halt("内置走位已停止 · "+ex.Message);return false;}
        }
        // Both BMR AI commands may clear a preset. Never clear an outside rotation,
        // or carry a write across a login, a provider change or a manual selection.
        private bool SendAi(bool enable,string? current)
        {
            if(aiExternal && current!=null || aiPort.Active()!=current || aiPort.ForcedOff() ||
                !aiLocal && current!=null && (priorDefinition==null || aiPort.Preset(current)!=priorDefinition))
                throw new InvalidOperationException("BMR 输出或强制停用状态已变化，未切换 AI");
            DemandMovement();
            try{return DService.Instance().Command.ProcessCommand(enable?"/bmrai on":"/bmrai off");}
            catch
            {
                // The command can throw after BMR applied it. Only reverse after
                // seeing the changed state, never resend the forward request.
                if(!aiRestoring)
                {
                    if(enable)aiStarted=true;else aiSuspended=true;
                    NoteMovementProblem("首次 AI 切换结果");
                }
                // A toggle may have cleared the original preset before failing.
                // Restore only that exact verified definition, never a replacement.
                if(!aiLocal && current!=null)
                {
                    try{PreserveRotation(current);}
                    catch{NoteMovementProblem("原输出预设");}
                }
                throw;
            }
        }
        private void PreserveRotation(string? current)
        {
            if(current==null)return;
            try
            {
                DemandMovement();
                if(aiPort.Active()==current)return;
                if(aiPort.ForcedOff() || priorDefinition==null || aiPort.Preset(current)!=priorDefinition ||
                    aiPort.Active()!=null || !CanWriteMovement())throw new InvalidOperationException("预设或角色已变化");
                aiPort.Set(current);
                if(!CanWriteMovement() || aiPort.Active()!=current)
                    throw new InvalidOperationException("原有 BMR 输出预设待核对");
            }
            catch
            {
                NoteMovementProblem("原输出预设");
                throw;
            }
        }
        private void SwitchLocalAi(bool enable,string? current)
        {
            if(!SendAi(enable,current))throw new InvalidOperationException("未受理 BMR AI 切换");
            aiSuspended=!enable;
            if(!CanWriteMovement() || aiPort.ForcedOff() || aiPort.Active()!=null)
                throw new InvalidOperationException("AI 切换后的输出预设未确认");
        }
        private void NoteMovementProblem(string issue)
        {
            if(restoreIssue==null)restoreIssue=issue;
            else if(!restoreIssue.Contains(issue,StringComparison.Ordinal))restoreIssue+="、"+issue;
        }
        // A returned command is only a request. An old DTR value can still be
        // displayed after the forward transition, especially on an immediate stop.
        private bool AwaitAiReceipt(long now)
        {
            if(restoreAi is not bool target)return false;
            bool? seen;
            try {seen=ReadAiIndicator(AiDisplay());}
            catch {seen=null;}
            if(seen==target && (forwardSeen || restoreSent)){aiReturned=true;return false;}
            if(now>=restoreDeadline)
            {
                NoteMovementProblem(target?"AI 开启状态":"AI 关闭状态");
                return false;
            }
            if(restoreSent || seen==null || seen==target)return true;
            forwardSeen=true;
            try
            {
                var active=aiPort.Active();
                if(active!=null && (aiExternal || aiLocal || active!=priorRotation))
                    throw new InvalidOperationException("已保留玩家选择的预设");
                if(!SendAi(target,active))
                {
                    // Retry only an explicit refusal. Never replay an accepted or ambiguous call.
                    if(++restoreAttempts<2){restoreNext=now+150;return true;}
                    NoteMovementProblem(target?"AI 开启请求被拒绝":"AI 关闭请求被拒绝");
                    return false;
                }
                restoreSent=true;
                PreserveRotation(active);
                aiReturned=ReadAiIndicator(AiDisplay())==target;
                return !aiReturned;
            }
            catch(Exception e)
            {
                NoteMovementProblem("AI 切换未确认（"+e.Message+"）");
                return restoreSent;
            }
        }
        private void RestoreSetting(string key,string label,bool original,ref bool outstanding,bool finalAttempt)
        {
            if(!outstanding)return;
            try
            {
                DemandMovement();
                if(AiSetting(key)!=original)ChangeSetting(key,original);
                outstanding=false;
            }
            catch
            {
                if(finalAttempt)NoteMovementProblem(label);
            }
        }
        private void EndMovementWatch()
        {
            try{aiPort.Watch(false);}
            catch{NoteMovementProblem("插件状态监听");}
            if(restoreIssue!=null && !aiStandalone)
            {
                bool? ai=aiReturned?null:aiSuspended?true:aiStarted?false:null;
                bool rotation=!aiExternal && (aiStarted || aiSuspended || priorRotation!=null);
                movementReview=new MovementReview(aiOwner,restoreIssue,
                    temporaryShow || ai.HasValue?aiSavedShow:null,temporaryActions?aiSavedActions:null,
                    temporaryMovement?aiSavedMovement:null,ai,rotation,priorRotation);
                reviewHint="";aiVerifiedUntil=providerSampleAt=0;noProvider=false;
                try{Log("BMR 归还待核对 · "+restoreIssue);}catch{ /* Diagnostics cannot retain a lease. */ }
            }
            aiReturned=false;
            aiStage=0;aiWatch=aiStarted=aiOn=temporaryShow=temporaryMovement=temporaryActions=false;
            aiExternal=aiStandalone=aiLocal=aiSuspended=aiRestoring=false;aiOwner=0;
            priorRotation=priorDefinition=restoreIssue=null;
            restoreAi=null;restoreSent=forwardSeen=false;restoreAttempts=settingAttempts=0;
            restoreNext=restoreDeadline=0;
            CaptureMovementRelease();
        }
        internal void AbandonMovement()
        {
            if(!aiWatch)return;
            // No game or BMR request is permitted here. This can also run after the
            // framework has stopped servicing callbacks.
            RevokeMovementLogin();
            combat.End();
            if(!aiStandalone && (aiStarted || aiSuspended || temporaryMovement || temporaryActions ||
                temporaryShow || combat.PendingRelease || restoreSent))
                NoteMovementProblem("走位、AI 设置和输出预设（登录或实例已结束）");
            EndMovementWatch();
        }
        internal void SettleMovement(bool closing=false)
        {
            if(!aiWatch){if(!closing)PollMovementReview();return;}
            if(!closing && !aiRestoring)
            {
                if(!aiLocal && (step==Stage.Center || step==Stage.Fight && (combat.Running || combat.AwaitingRaise)))
                {
                    if(!aiPort.Changed)return;
                    Halt("战斗插件已更换，停止本次 BMR 走位");
                }
                // Keep the local lease across a death, wipe, recommence and loot handling.
                if(aiLocal && armed && step is (Stage.Center or Stage.Fight or Stage.Queue or Stage.Enter or Stage.Won or Stage.Loot or Stage.Exit))
                {
                    if(step==Stage.Enter && aiStage==2 && Round.State is (Phase.Walking or Phase.Targeting))
                    {
                        if(CheckLocalMovement(Now))return;
                    }
                    else
                    {
                        if(aiStage<2 || step is not (Stage.Enter or Stage.Center or Stage.Fight) || !aiPort.Changed)return;
                        Halt("BossModReborn 插件已更换，停止本模块走位");
                    }
                }
            }
            if(aiStandalone){EndMovementWatch();return;}
            long now=Now;
            if(!aiRestoring)
            {
                aiRestoring=true;
                restoreDeadline=now+3000;
                restoreAi=aiSuspended ? true : aiStarted ? false : null;
                forwardSeen=aiLocal ? aiStage>=2 : aiOn;
            }
            if(!SameMovementLogin() || aiPort.Changed)
            {
                if(aiLocal && !aiExternal)combat.RestoreOutput(false,0);
                NoteMovementProblem("AI 和输出预设（角色、登录或战斗插件已变化）");
                EndMovementWatch();
                return;
            }
            if(now<restoreNext && now<restoreDeadline)return;
            if(!InventoryPort.Same(aiOwner) && now<restoreDeadline)return;
            if(restoreAi.HasValue)
            {
                if(AwaitAiReceipt(now))return;
                restoreAi=null;
            }
            bool finalAttempt=++settingAttempts>=3 || now>=restoreDeadline;
            RestoreSetting("ForbidMovement","禁止移动",aiSavedMovement,ref temporaryMovement,finalAttempt);
            RestoreSetting("ForbidActions","禁止动作",aiSavedActions,ref temporaryActions,finalAttempt);
            RestoreSetting("ShowDTR","状态栏显示",aiSavedShow,ref temporaryShow,finalAttempt);
            if(!finalAttempt && (temporaryMovement || temporaryActions || temporaryShow))
            {
                restoreNext=now+150;
                return;
            }
            if(aiLocal && !aiExternal)
            {
                try
                {
                    if(!combat.RestoreOutput(CanWriteMovement(),aiOwner))NoteMovementProblem("原输出预设");
                }
                catch{NoteMovementProblem("原输出预设");}
            }
            if(combat.PendingRelease)NoteMovementProblem("临时战斗预设或默认预设可见性");
            EndMovementWatch();
        }
        private void ResumeLocal()
        {
            if(!MovementReady()){Message=MovementNotice;return;}
            if(!Party.HasLeader || Selected==Role.None)
            {Log(Message="请先组队并选择接刀或输出。",true);return;}
            if(Party.Zone!=Territory ||
               GameState.ContentFinderCondition!=DutyPort.FinderId || GameState.IsDutyCompleted ||
               !DService.Instance().DutyState.IsDutyStarted || !InventoryPort.Same(actor) ||
               !Game.Sample(Phase.Opening).Alive || team==null)
            {Log(Message="请进入追忆战，确认角色存活且副本尚未通关。",true);return;}
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
            combat.ExternalRotation=ExternalRotation;
            combat.OutputOnly=ConfiguredMovement;
#else
            combat.OutputOnly=config.Move(actor);
#endif
            if(!combat.Probe(config.Preset??"",out var why)){Log(Message=why,true);return;}
            if(!Nav.IsPluginEnabled()){Log(Message="请先开启 Navex",true);return;}
            Round.Leave();
            jobAtStart=InventoryPort.Job;bound=Party;lastReported=false;pendingStart=false;
            pulls=0;completed=0;confirmedEnd=false;queued=false;epochs=settledEpochs=[];
            me=new Signal{Sequence=1,Round=Random.Shared.NextInt64(1,long.MaxValue)};
            duty=new DutyPort(actor,bound.Leader,team.Ids);
            chosenMovement=combat.OutputOnly;
            localRun=true;mode=Mode.Once;armed=true;
            Go(Stage.Enter,"本端接手战斗，不报名、不自动分配",30_000);
        }
    }

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    private sealed partial class Session
    {
        private readonly HazardObserver observer=new();
        private readonly VarisPlanner planner=new();
        private long planAt,nextRouteNotice,lastPlan;
        private uint lastDanger;
        private int lastGap;
        private bool lastPush,lastSpread;
        private string routeSummary="";
        private void ResetArena()
        {
            ResetStack();
            fence.Reset();fenceAt=naviRetry=0;
            planner.Reset();planAt=nextRouteNotice=lastPlan=0;
            lastDanger=0;lastGap=0;lastPush=lastSpread=false;routeSummary="";
        }
        private readonly StackWindow stackGuard=new();
        private long stackAt,stackProofUntil;
        private uint stackAction;
        private ulong stackPeer;
        private void ResetStack()
        {
            stackGuard.Reset();stackAt=stackProofUntil=0;stackAction=0;stackPeer=0;
        }
        private static bool LiveVaris(IBattleNPC? npc)=>npc!=null && npc.IsValid() &&
            npc.DataID==11589 && npc.NameID==9341 && !npc.IsDead && npc.CurrentHp>0 &&
            (npc.StatusFlags&StatusFlags.InCombat)!=0;
        private static IBattleNPC? FindVaris()
        {
            if(TargetManager.Target is IBattleNPC selected && LiveVaris(selected))return selected;
            foreach(var obj in DalamudServices.ObjectTable)
                if(obj is IBattleNPC npc && LiveVaris(npc))return npc;
            return null;
        }
        private static bool StackReady(IPlayerCharacter p)=>p.IsValid() && !p.IsDead && p.CurrentHp>0 &&
            p.GameObjectID is not (0 or 0xE0000000) && (p.StatusFlags&StatusFlags.InCombat)!=0 &&
            !p.StatusList.HasStatus(1271) && !p.StatusList.HasStatus(149) && !p.StatusList.HasStatus(2285);
        private unsafe IPlayerCharacter? StackPartner()
        {
            var party=Game.Party();
            ulong cid=StackWindow.Approved(bound,party,actor);
            if(cid==0)return null;
            int index=party.First==cid?0:1;
            uint entity;
            if(LocalPlayerState.IsInCrossRealmParty)
            {
                var m=InfoProxyCrossRealm.GetGroupMember((uint)index);
                if(m==null || m->ContentId!=cid)return null;
                entity=m->EntityId;
            }
            else
            {
                var m=DalamudServices.PartyList[index];
                if(m==null || m.ContentId!=cid)return null;
                entity=m.EntityId;
            }
            if(entity is 0 or 0xE0000000 ||
               DalamudServices.ObjectTable.SearchByEntityID(entity) is not IPlayerCharacter peer ||
               !StackReady(peer) || !peer.IsTargetable || peer.EntityID!=entity ||
               peer.ContentID!=0 && peer.ContentID!=cid || (peer.StatusFlags&StatusFlags.PartyMember)==0)return null;
            return peer;
        }
        private bool StackActive()=>config.GuardStack && Selected==Role.Catch && jobAtStart==21 &&
            armed && !cancelled && combat.Running && step==Stage.Fight && !aiPort.Changed &&
            !aiRestoring && aiOwner==actor && InventoryPort.Same(actor) && InventoryPort.Job==21 &&
            DalamudServices.ClientState.TerritoryType==Territory && Game.Combat &&
            DService.Instance().DutyState.IsDutyStarted && GameState.ContentFinderCondition==DutyPort.FinderId &&
            !GameState.IsDutyCompleted;
        private void TickStack(long now)
        {
            if(now<stackAt)return;
            stackAt=now+100;
            try
            {
                if(!StackActive()){stackGuard.Reset();stackAction=0;return;}
                PollStack(now);
            }
            catch(Exception ex)
            {
                ResetStack();stackAt=now+3000;
                Log("双分摊保护检查中断 · "+ex.GetType().Name);
            }
        }
        private unsafe void PollStack(long now)
        {
            var p=DalamudServices.ObjectTable.LocalPlayer;
            if(p==null || !StackReady(p)){stackGuard.Reset();stackAction=0;return;}
            if(stackAction!=0)
            {
                var who=StackPartner();
                bool observed=who!=null && who.GameObjectID==stackPeer &&
                    who.StatusList.HasStatus(stackAction==16464?1858u:1457u);
                if(!observed && now<stackProofUntil)return;
                Log($"双分摊保护 {stackAction} 队友状态回读={observed}");
                stackAction=0;
            }
            var boss=FindVaris();
            if(boss==null){stackGuard.Reset();return;}
            bool cast=boss.IsCasting && boss.CastActionType==BzGame.ActionType.Action;
            ulong source=boss.GameObjectID;
            stackGuard.Boss(now,source,cast?boss.CastActionID:0,cast?boss.CurrentCastTime:0,cast?boss.TotalCastTime:0);
            if(stackGuard.Burst(now) && p.StatusList.HasStatus(2098))
            {
                if(StackPartner() is {} hit)
                    stackGuard.Mark(now,hit.GameObjectID,hit.StatusList.HasStatus(2098));
                return;
            }
            if(!stackGuard.Pending(now) || !observer.Sample(actor) || observer.Self.Id!=p.GameObjectID ||
               observer.Party.Length!=1 || observer.Party[0].Dead || stackGuard.Lanes(now,observer.Actors)==0)return;
            ulong id=observer.Party[0].Id;
            if(!stackGuard.CanSend(now,id) || id==p.GameObjectID || Round.ContactBusy ||
               combat.ContactPause || !StackWindow.Overlap(observer.Self.Position,observer.Party[0].Position) ||
               StackPartner() is not {} peer || peer.GameObjectID!=id || !combat.CanGuardShock(actor,21))return;
            const BzGame.ActionType type=BzGame.ActionType.Action;
            var am=BzGame.ActionManager.Instance();
            if(am==null || !StackReady(p) || !StackReady(peer) || am->ActionQueued || am->AnimationLock!=0)return;
            // Shake It Off consumes certain personal buffs. Never spend one here or
            // interpret a target/status error as permission to change the action.
            bool covered=peer.StatusList.HasStatus(1858) || peer.StatusList.HasStatus(1457) ||
                peer.StatusList.HasStatus(2679) || peer.StatusList.HasStatus(2680);
            bool cooling=am->IsRecastTimerActive(type,16464);
            bool consumes=cooling && (p.StatusList.HasStatus(87) || p.StatusList.HasStatus(89) ||
                p.StatusList.HasStatus(912) || p.StatusList.HasStatus(3832) || p.StatusList.HasStatus(735) ||
                p.StatusList.HasStatus(2678) || p.StatusList.HasStatus(2679) || p.StatusList.HasStatus(1857));
            uint action=StackWindow.Choose(covered,cooling,consumes,cooling && am->IsRecastTimerActive(type,7388));
            ulong target=action==16464?id:p.GameObjectID;
            if(action==0 || am->GetAdjustedActionId(action)!=action || am->IsRecastTimerActive(type,action) ||
               !StackActive() || !LiveVaris(boss) || boss.GameObjectID!=source ||
               p.GameObjectID!=DalamudServices.ObjectTable.LocalPlayer?.GameObjectID ||
               StackPartner() is not {} current || current.GameObjectID!=id || !StackReady(p) ||
               !(Vector3.DistanceSquared(p.Position,current.Position)<=29.8f*29.8f))return;
            float gcd=am->IsRecastTimerActive(type,46)?am->GetRecastTime(type,46)-am->GetRecastTimeElapsed(type,46):0;
            long request=Now;
            if(am->GetActionStatus(type,action,target)!=0 ||
               !ShockWindow.Weave(21,p.IsCasting,am->ActionQueued,am->AnimationLock,gcd) ||
               request-now>150 || !stackGuard.CanSend(request,id) || !config.GuardStack ||
               Round.ContactBusy || combat.ContactPause || !StackWindow.Overlap(p.Position,current.Position) ||
               cancelled || aiPort.Changed || !combat.Running || GameState.IsDutyCompleted)return;
            stackGuard.Sent();stackAction=action;stackPeer=id;stackProofUntil=request+1800;
            bool accepted=am->UseAction(type,action,target);
            Log($"双分摊保护请求={action} 返回={accepted} 间隔={Vector3.Distance(p.Position,current.Position):F1}");
        }

        private readonly ShockWindow shock=new();
        private long sampleShock,confirmShock;
        private uint shockStatus;
        private void ResetShock()
        {
            shock.Reset();sampleShock=confirmShock=0;shockStatus=0;
        }
        private void TickShock(long now)
        {
            if(!config.GuardShock || ShockAction(jobAtStart)==0 || !combat.Running || cancelled)
            {ResetShock();return;}
            if(now<sampleShock)return;
            sampleShock=now+90;
            try { PollShock(now); }
            catch(Exception e)
            {
                shock.Reset();shockStatus=0;sampleShock=now+3000;
                Log("防击退检查中断 · "+e.GetType().Name);
            }
        }
        private unsafe void PollShock(long now)
        {
            if(!InventoryPort.Same(actor) || InventoryPort.Job!=jobAtStart || aiPort.Changed ||
               !DService.Instance().DutyState.IsDutyStarted || GameState.ContentFinderCondition!=DutyPort.FinderId ||
               GameState.IsDutyCompleted || !Game.Combat) {shock.Reset();return;}
            var p=DalamudServices.ObjectTable.LocalPlayer;
            if(p==null || !p.IsValid() || p.IsDead || p.CurrentHp==0){shock.Reset();return;}
            if(shockStatus!=0)
            {
                bool observed=p.StatusList.HasStatus(shockStatus);
                if(!observed && now<confirmShock)return;
                Log($"防击退状态 {shockStatus} 回读={observed}，未据此判定免疫生效");
                shockStatus=0;
            }
            var boss=FindVaris();
            if(boss==null)return;
            bool casting=boss.IsCasting && boss.CastActionType==BzGame.ActionType.Action;
            ulong id=boss.GameObjectID;
            if(!shock.Observe(now,id,casting?boss.CastActionID:0,casting?boss.CurrentCastTime:0,
                casting?boss.TotalCastTime:0))return;
            if(p.StatusList.HasStatus(160) || p.StatusList.HasStatus(1209)){shock.Reset();return;}
            if(!ShockWindow.Danger(boss.Position,p.Position) || p.IsCasting || p.StatusList.HasStatus(1271) ||
               p.StatusList.HasStatus(149) || p.StatusList.HasStatus(2285))return;
            const BzGame.ActionType type=BzGame.ActionType.Action;
            var am=BzGame.ActionManager.Instance();
            uint action=ShockAction(jobAtStart);
            if(action==0 || am==null || am->ActionQueued || am->AnimationLock!=0 ||
               am->GetAdjustedActionId(action)!=action || am->IsRecastTimerActive(type,action))return;
            if(!combat.CanGuardShock(actor,jobAtStart) || aiPort.Changed || !InventoryPort.Same(actor) ||
               InventoryPort.Job!=jobAtStart || !armed || step!=Stage.Fight ||
               !DService.Instance().DutyState.IsDutyStarted || GameState.ContentFinderCondition!=DutyPort.FinderId ||
               !LiveVaris(boss) || boss.GameObjectID!=id || !p.IsValid() || p.IsDead ||
               p.GameObjectID!=DalamudServices.ObjectTable.LocalPlayer?.GameObjectID ||
               !ShockWindow.Danger(boss.Position,p.Position))return;
            // Only read the physical job's own GCD. Casters wait for a cast gap.
            var basis=ShockGcd(jobAtStart);
            uint trigger=basis==0 ? 0 : am->GetAdjustedActionId(basis);
            float gcd=trigger!=0 && am->IsRecastTimerActive(type,trigger)
                ? am->GetRecastTime(type,trigger)-am->GetRecastTimeElapsed(type,trigger) : 0;
            if(am->GetActionStatus(type,action,p.GameObjectID)!=0 ||
               !ShockWindow.Weave(jobAtStart,p.IsCasting,am->ActionQueued,am->AnimationLock,gcd) ||
               Now-now>150 || !config.GuardShock || cancelled || !combat.Running ||
               GameState.IsDutyCompleted || !Game.Combat || aiPort.Changed)return;
            shock.Reset(); // At most one dispatch, even if UseAction fails or re-enters stop.
            shockStatus=ShockStatus(action);confirmShock=now+1800;
            var at=p.Position;
            bool result=am->UseAction(type,action,p.GameObjectID);
            Log($"魔导冲击预警 防击退请求={action} 返回={result} 位置=({at.X:F1},{at.Z:F1})");
        }

        private readonly FenceTrace fence=new();
        private long fenceAt,naviRetry;
        private void TraceFence(long now)
        {
            if(aiStandalone || now<fenceAt || (aiLocal?aiStage!=BmrMovement:!aiOn) || !aiWatch ||
               aiRestoring || aiOwner!=actor || aiPort.Changed || !combat.Running || cancelled)return;
            fenceAt=now+80;
            try
            {
                if(!armed || step!=Stage.Fight || !Game.Combat || GameState.IsDutyCompleted ||
                   GameState.ContentFinderCondition!=DutyPort.FinderId || !DService.Instance().DutyState.IsDutyStarted ||
                   !InventoryPort.Same(actor) || InventoryPort.Job!=jobAtStart ||
                   DalamudServices.ObjectTable.LocalPlayer is not {} p || !p.IsValid() || p.IsDead || p.CurrentHp==0)
                {fence.Reset();return;}
                var pos=p.Position;
                var here=new Vector2(pos.X,pos.Z);
                bool bound=p.StatusList.HasStatus(2285),stun=p.StatusList.HasStatus(149);
                if(!fence.Sample(now,here,bound,stun))return;
                // Optional getter. Distinguish an unavailable endpoint from an actual null target.
                bool available=false;
                Vector2? goal=null;
                if(now>=naviRetry && !aiPort.Changed)
                {
                    try
                    {
                        var target=DalamudServices.PluginInterface.GetIpcSubscriber<Vector3?>("BossMod.AI.NaviTargetPos").InvokeFunc();
                        if(target is {} t)goal=new Vector2(t.X,t.Z);
                        available=true;
                    }
                    catch(Exception){naviRetry=now+3000;}
                }
                bool? Flag(string key)
                {
                    try{return aiPort.Movement(key);}
                    catch(Exception){return null;}
                }
                static char Bit(bool? flag)=>flag switch {true=>'1',false=>'0',_=>'?'};
                static string Point(Vector2? v)=>v is {} a?FormattableString.Invariant($"({a.X:F2},{a.Y:F2})"):"none";
                var nav=Flag("BossMod.AI.IsNavigating");
                var forced=Flag("BossMod.Movement.IsMoving");
                var requested=Flag("BossMod.Movement.IsMoveRequested");
                if(cancelled || aiPort.Changed || Now-now>150 ||
                   !fence.Emit(now,here,goal,available,nav,forced,requested,out var side))return;
                Log($"fence t={now} p={Point(here)} goal={(available?Point(goal):"?")} dir={side} nav={Bit(nav)} forced={Bit(forced)} requested={Bit(requested)} bound={Bit(bound)} stun={Bit(stun)} own={Point(Round.Destination)} phase={Round.State}");
            }
            catch(Exception){fence.Reset();fenceAt=now+3000;}
        }

        private void TickArena(long now)
        {
            // Party support is independent of the movement owner, including default BMR.
            TickStack(now);
            TraceFence(now);
            if(!aiLocal || aiStage!=2 || now<planAt) return;
            planAt=now+100;
            try
            {
                if(lastPlan!=0 && now-lastPlan>500)
                {
                    // A frame hitch invalidates the old path. Do not reuse a stale sample.
                    Round.Steer(now,default,null);
                    if(now-lastPlan>1000)planner.AfterHitch(now);
                }
                lastPlan=now;
                if(cancelled || !combat.Running || aiOwner!=actor || aiPort.Changed ||
                    !Game.Combat || Round.State is not (Phase.Waiting or Phase.Selected or Phase.Confirmed) ||
                    !DService.Instance().DutyState.IsDutyStarted || !observer.Sample(actor) || observer.Self.Dead ||
                    DalamudServices.ObjectTable.LocalPlayer is not {} player || !player.IsValid() ||
                    player.GameObjectID!=observer.Self.Id ||
                    player.StatusList.HasStatus(1271) || player.StatusList.HasStatus(149) ||
                    player.StatusList.HasStatus(2285))
                {
                    Round.Steer(now,default,null); routeSummary="";return;
                }
                var me=observer.Self;
                var dest=planner.Plan(now,me,observer.Party,observer.Actors,Selected,jobAtStart,TargetManager.Target?.GameObjectID??0);
                if (cancelled || Now-now>450 || aiPort.Changed || !InventoryPort.Same(actor) ||
                    GameState.ContentFinderCondition!=DutyPort.FinderId || GameState.IsDutyCompleted ||
                    !aiStandalone && (ReadAiIndicator(AiDisplay())!=false ||
                    dest.HasValue && (aiPort.Movement("BossMod.AI.IsNavigating")!=false ||
                                      aiPort.Movement("BossMod.Movement.IsMoving")!=false)))
                {
                    Round.Steer(now,default,null);routeSummary="走位已让出";
                    if (now>=nextRouteNotice) { nextRouteNotice=now+2500; Log("本轮走位暂时让出，核对 BMR 移动和副本状态"); }
                    return;
                }
                var previous=Round.Destination;
                bool ok=Round.Steer(now,me.Position,dest);
                bool changed=lastDanger!=planner.Soonest || lastGap!=planner.GapX ||
                    lastSpread!=planner.Spreading || lastPush!=planner.Knockback;
                if(changed || previous!=Round.Destination || !ok && now>=nextRouteNotice)
                {
                    lastDanger=planner.Soonest;lastGap=planner.GapX;
                    lastSpread=planner.Spreading;lastPush=planner.Knockback;
                    string to=dest is {} q?$"({q.X:F1},{q.Y:F1})":"原地";
                    routeSummary=lastGap!=0?$"安全道 X={lastGap}":lastDanger!=0?$"避让 {lastDanger}":
                        planner.Counter?"招架反击，靠近场中":lastPush?"准备击退":lastSpread?"分散":planner.BackToCenter?"回场内":planner.Front?"引导首领背对队友":planner.Behind?"避开首领正面":dest.HasValue?"靠近目标":"";
                    if(!ok) routeSummary="等待路线空闲";
                    if(changed || now>=nextRouteNotice || dest.HasValue && !previous.HasValue && ok)
                    {
                        nextRouteNotice=now+(ok?450:2000);
                        Log($"arena p=({me.Position.X:F1},{me.Position.Z:F1}) to={to} ok={ok} act={lastDanger} n={planner.Count} lines={planner.Lines} gap={lastGap} push={lastPush} spread={lastSpread} counter={planner.Counter} face={planner.FirstAngle:F3} tank={planner.Threat:X} front={planner.Front} behind={planner.Behind}");
                    }
                }
            }
            catch(Exception ex)
            {
                Round.Steer(now,default,null);
                if(now>=nextRouteNotice){Log("本帧未能确认场地 "+ex.GetType().Name);nextRouteNotice=now+3000;}
            }
        }
    }
#endif

    // Single attempt at the Crystarium NPC. No movement, teleport, generic
    // dialog clicks, automatic closing, purchase, or retained game pointers.
    internal sealed class IdolMerchant(ulong owner)
    {
        internal enum Result { Waiting, Ready, Stopped }
        internal const uint Entry = 3539044;
        private ulong objectId;
        private long deadline;
        private bool interacted, selected, stopped;
        private string reason = "";

        private Result Stop(string explanation, out string why)
        {
            stopped = true;
            why = reason = explanation;
            return Result.Stopped;
        }

        private static unsafe uint Visible(string name) =>
            BzAddon.TryGetByName(name, out BzGui.AtkUnitBase* addon) &&
            addon != null && addon->IsVisible && addon->IsReady ? addon->Id : 0u;

        internal unsafe Result Tick(bool authorized, out string why)
        {
            if (stopped) { why = reason; return Result.Stopped; }
            if (!authorized || !InventoryPort.Same(owner) || DalamudServices.ClientState.TerritoryType != IdolShop.Zone ||
                DalamudServices.DutyState.IsDutyStarted || DalamudServices.Condition[ConditionFlag.InCombat] ||
                DalamudServices.ObjectTable.LocalPlayer is not { IsDead: false, CurrentHp: > 0 } me)
                return Stop("角色、区域或兑换授权已变化。", out why);
            if (Visible("SelectYesno") != 0 || Visible("ShopExchangeItemDialog") != 0 ||
                Visible("ShopExchangeCurrencyDialog") != 0 || Visible("ShopExchangeItem") != 0)
                return Stop("请先处理已有的兑换或确认窗口。", out why);

            var npc = TargetManager.Target;
            uint shop = Visible("InclusionShop");
            if (shop != 0)
            {
                var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInclusionShop.Instance();
                if (npc == null || !npc.IsValid() || npc.ObjectKind != ObjectKind.EventNpc ||
                    npc.DataID != IdolShop.Merchant || (objectId != 0 && npc.GameObjectID != objectId) ||
                    agent == null || !agent->IsAgentActive() || agent->GetAddonId() != shop ||
                    agent->Data == null || agent->Data->InclusionShopId != IdolShop.Shop)
                    return Stop("已打开的商店与指定商人不符。", out why);
                if (agent->Data->IsShopReady && !agent->Data->NeedsAddonRefresh)
                {
                    why = "莫雯商会的商人已就绪。";
                    return Result.Ready;
                }
            }
            long now = InventoryPort.Now;
            if (deadline == 0) deadline = now + 8_000;
            if (now > deadline) return Stop("打开莫雯商会商店超时，未重发。", out why);
            why = "等待莫雯商会的商人打开商店。";
            if (shop != 0) return Result.Waiting;
            var selector = BzGame.Event.EventHandlerSelector.Instance();
            if (selector == null) return Stop("商店选择器未就绪。", out why);
            uint icon = Visible("SelectIconString"), text = Visible("SelectString");
            if (!interacted)
            {
                if (selector->Target != null || icon != 0 || text != 0 || Visible("Talk") != 0)
                    return Stop("已有对话或菜单，未开始新的商店交互。", out why);
                IGameObject? found = null;
                foreach (var obj in DalamudServices.ObjectTable)
                {
                    if (obj == null || !obj.IsValid() || obj.ObjectKind != ObjectKind.EventNpc ||
                        obj.DataID != IdolShop.Merchant || !obj.IsTargetable || obj.GameObjectID == 0 ||
                        !(Vector3.DistanceSquared(me.Position, obj.Position) <= 12.25f) || !obj.IsReachable()) continue;
                    if (found != null) return Stop("附近有多个同编号商人，未开始交互。", out why);
                    found = obj;
                }
                if (found == null) return Stop("请先到水晶都莫雯商会的商人身旁。", out why);
                objectId = found.GameObjectID;
                if (npc?.GameObjectID != objectId) TargetManager.Target = found;
                if (TargetManager.Target?.GameObjectID != objectId)
                    return Stop("未能确认商人目标。", out why);
                interacted = true;
                if (!found.Interact()) return Stop("商店交互未受理，未重发。", out why);
                return Result.Waiting;
            }
            if (npc == null || !npc.IsValid() || npc.GameObjectID != objectId ||
                npc.DataID != IdolShop.Merchant || npc.ObjectKind != ObjectKind.EventNpc ||
                !(Vector3.DistanceSquared(me.Position, npc.Position) <= 12.25f))
                return Stop("商人目标或交互距离变化。", out why);
            if (selected || selector->Target == null || (icon == 0 && text == 0)) return Result.Waiting;
            if ((nint)selector->Target != npc.Address || selector->AddonId == 0 ||
                (icon != 0 && text != 0) || selector->AddonId != (icon != 0 ? icon : text) ||
                selector->OptionsCount <= 0 || selector->OptionsCount > selector->Options.Length)
                return Stop("当前菜单与商人不匹配，未选择。", out why);
            int row = -1;
            for (int i = 0; i < selector->OptionsCount; ++i)
            {
                ref var option = ref selector->Options[i];
                if (option.Handler == null || option.Handler->Info.EventId.Id != Entry) continue;
                if (row != -1 || option.GlobalIndex != i)
                    return Stop("商店入口不唯一或次序已变化，未选择。", out why);
                row = i;
            }
            var events = BzGame.Event.EventFramework.Instance();
            if (row < 0 || events == null || events->GetEventHandlerById(Entry) != selector->Options[row].Handler)
                return Stop("未找到可验证的综合商店入口。", out why);
            selected = true;
            events->InteractWithHandlerFromSelector(row);
            return Result.Waiting;
        }
    }

    // One immutable, personal purchase list. The session creates this only
    // after its own party, budget and complete collection checks. No retries.
    internal sealed partial class IdolFinish
    {
        private enum Phase { Start, Open, Find, Order, Settle, Close, VerifyClose, Done }
        private readonly ulong owner;
        private readonly uint[] items;
        private readonly int initial;
        private readonly Func<uint,bool> authorized;
        private readonly IdolMerchant merchant;
        private Phase phase;
        private ulong npc;
        private uint shop;
        private long until, next;
        private int cancelled, lastPage = -1;
        private bool uncertain;
        private IdolShop.Order? order;
#if !BOZJA_CHECKS || BOZJA_REDEEM_CHECKS
        internal Func<uint,bool,string?>? BeforeDispatch { get; init; }
#endif

        internal bool Running => phase != Phase.Done;
        internal bool Pending => uncertain || order?.Selected==true;
        internal bool MightHaveCharged { get; private set; }
        internal static bool ReviewClosed=>Idle();
        internal bool Closed { get; private set; }
        internal bool Succeeded => !Running && Closed && !Pending && Error.Length == 0 &&
            ConfirmedCount > 0 && ConfirmedCount == items.Length;
        internal int ConfirmedCount { get; private set; }
        internal int Spent { get; private set; }
        internal string Status { get; private set; } = "等待核实雕像兑换清单。";
        internal string Error { get; private set; } = "";
        internal uint Current => ConfirmedCount < items.Length ? items[ConfirmedCount] : 0;

        internal IdolFinish(ulong owner, IReadOnlyList<uint> items, int expectedIdols, Func<uint,bool> authorized)
        {
            this.owner = owner; initial = expectedIdols; this.authorized = authorized;
            merchant = new IdolMerchant(owner);
            this.items = items is { Count: > 0 and <= 85 } ? items.ToArray() : [];
            if (owner == 0 || authorized == null || this.items.Length is < 1 or > 85 ||
                this.items.Distinct().Count() != this.items.Length ||
                this.items.Any(x=>IdolShop.Cost(x) == 0 || IdolShop.Series(x) == 0))
                End("兑换清单无效或含重复物品。");
            else if (initial < this.items.Sum(x=>IdolShop.Cost(x)))
                End("这批装备所需的雕像超过本角色的可用数量。");
        }

        internal void Cancel() => Interlocked.Exchange(ref cancelled,1);
        internal void DetachForReview()
        {
            Cancel();
            if(Running)End("已切换角色，停止兑换并保留未决回执。");
        }
        private bool Cancelled => Volatile.Read(ref cancelled) != 0;

        // The owning batch validates the independent full scan before resolving
        // this terminal order. No phase can return to Find or Order from here.
        internal bool RecordReview(bool received)
        {
            if(Running || !Pending || Current==0 || !ReviewClosed)return false;
            if(received){Spent+=IdolShop.Cost(Current);++ConfirmedCount;}
            order=null;
            uncertain=false;
            Closed=true;
            return true;
        }

        private void Fail(string reason)
        {
            if (Error.Length == 0) Error = reason;
            Status = Error;
        }

        private void End(string reason)
        {
            if (reason.Length != 0) Fail(reason);
            phase = Phase.Done;
            Status = Error.Length > 0 ? Error : $"已确认 {ConfirmedCount} 件装备入包，共消耗 {Spent} 个雕像。";
        }

        private bool Allowed()
        {
            if (Cancelled || Current == 0) return false;
            try { if (authorized(Current) && !Cancelled) return true; }
            catch (Exception ex) { Fail($"兑换授权检查异常（{ex.GetType().Name}）。"); }
            Cancel(); return false;
        }

        // This is the live bag and armory only. Authoritative off-character
        // ownership and reservation policy remain the session's responsibility.
        private bool CheckItems(out string why)
        {
            var bag = new InventoryView(owner);
            try { InventoryPort.Read(bag, countsOnly:true); }
            catch (InvalidOperationException e) { why = e.Message; return false; }
            if (bag.Bag.GetValueOrDefault(BozjaLoot.Idol) != initial - Spent)
            { why = "随身雕像数量与本批次的扣款记录不一致。"; return false; }
            for (int i = 0; i < items.Length; ++i)
                if (bag.Live.GetValueOrDefault(items[i]) != (i < ConfirmedCount ? 1 : 0))
                { why = $"装备 {items[i]} 的持有量已变化。"; return false; }
            if (Current != 0 && bag.BagFree < 1)
            { why = "普通背包没有可用空格。"; return false; }
            why = ""; return true;
        }

        private void Stop(string why, long now)
        {
            if (why.Length != 0) Fail(why);
            if (shop == 0 || Pending) { End(why); return; }
            phase = Phase.Close; until = now + 3_000;
        }

        // Called on the framework thread, also after Cancel until Running is false.
        internal void Tick()
        {
            if (!Running) return;
            try { Step(InventoryPort.Now); }
            catch (Exception ex)
            {
                uncertain |= order?.Selected==true;
                MightHaveCharged |= order?.MightHaveCharged==true;
                End($"兑换状态异常（{ex.GetType().Name}），已停止，请核对物品和窗口。");
            }
        }

        private void Step(long now)
        {
            if (phase is Phase.Close or Phase.VerifyClose) { FinishWindow(now); return; }
            if (phase == Phase.Order)
            {
                // Order.Tick(false) forbids a new selection or confirmation and
                // still observes any transaction that had already been submitted.
                bool permission = Same(owner) && (order!.Submitted || Owns(shop,npc,out _,out _,out _)) && Allowed();
                if (!permission)
                {
                    Cancel();
                    if (order?.Selected!=true) { order = null; Stop("已取消兑换，未选中商品。",now); return; }
                }
                var result = order!.Tick(permission,out string message);
                Status = message;
                if (result == IdolShop.Receipt.Pending) return;
                bool selected=order.Selected;
                MightHaveCharged=result!=IdolShop.Receipt.Confirmed && order.MightHaveCharged;
                order = null;
                if (result != IdolShop.Receipt.Confirmed)
                {
                    if (!selected) { Stop(message,now); return; }
                    uncertain = true;
                    End(message + " 本批次不再提交，请核对背包和商店。"); return;
                }
                Spent += IdolShop.Cost(Current); ++ConfirmedCount;
                Status = $"已到账 {ConfirmedCount}/{items.Length} 件，已花费 {Spent} 个雕像。";
                phase = Phase.Settle; until = now + 5_000; next = now + 200;
                return;
            }

            if (!Same(owner)) { End("角色或区域已变化，请核对商店。"); return; }
            if (phase == Phase.Settle)
            {
                if (now < next) return;
                if (OtherWindow() && now < until) return;
                if (!Owns(shop,npc,out _,out bool stable,out bool dialog))
                { End("兑换后商店归属已变化，请核对本批次。"); return; }
                if (dialog || !stable)
                {
                    if (now > until) End("装备已收取，但商店尚未稳定。请人工核对窗口。");
                    return;
                }
                if (!CheckItems(out string why)) { Stop(why,now); return; }
                if (Cancelled || Current == 0)
                { Stop(Cancelled ? "已停止后续兑换，提交过的物品已核对。" : "",now); return; }
                phase = Phase.Find; until = now + 6_000; lastPage = -1;
                return;
            }

            if (!Allowed()) { Stop("已撤销该批次的兑换授权。",now); return; }
            if (phase == Phase.Start)
            {
                if (!Idle()) { End("已有商店或交互窗口，本次不接管。"); return; }
                if (!CheckItems(out string why)) { End(why); return; }
                if (Cancelled) { End("已取消兑换。"); return; }
                var result = merchant.Tick(true,out string info);
                if (result != IdolMerchant.Result.Waiting || (npc = MerchantTarget()) == 0)
                { End(result == IdolMerchant.Result.Stopped ? info : "无法确认本次商人交互。"); return; }
                phase = Phase.Open; Status = info; until = now + 8_000; return;
            }

            if (phase == Phase.Open)
            {
                if (now > until || MerchantTarget() != npc) { End("商人目标变化或开店超时。"); return; }
                var result = merchant.Tick(true,out string info);
                Status = info;
                if (result == IdolMerchant.Result.Stopped) { End(info); return; }
                if (result != IdolMerchant.Result.Ready) return;
                shop = ActiveWindow();
                if (shop == 0 || !Owns(shop,npc,out _,out _,out bool dialog) || dialog)
                { End("无法将当前商店绑定到本次交互。"); return; }
                phase = Phase.Find; until = now + 6_000; next = now + 150; return;
            }

            if (!Owns(shop,npc,out int page,out bool loaded,out bool popup) || popup)
            { End("商店、目标或弹窗归属发生变化，未发出新的兑换。"); return; }
            if (now > until) { Stop("等待目标商品超时。"+Status,now); return; }
            if (!loaded || now < next || page == lastPage) return;
            next = now + 150;
            if (!IdolShop.TryShowItem(Current,out bool changed,out string detail))
            { Status = detail; return; }
            if (changed) { lastPage = page; Status = detail; next = now + 350; return; }
            if (!IdolShop.TryQuote(Current,out var q,out string issue)) { Status = issue; return; }
            if (q.Owner != owner || q.NpcObject != npc || q.Addon != shop || q.ItemId != Current ||
                q.Price != IdolShop.Cost(Current) || q.InitialIdols != initial - Spent || q.BagFree < 1)
            { Stop("商品、价格、雕像余额或背包状态变化，未兑换。",now); return; }
            if (!CheckItems(out string problem)) { Stop(problem,now); return; }
            if (!Allowed()) { Stop("已取消兑换。",now); return; }
            order = new IdolShop.Order(q);
#if !BOZJA_CHECKS || BOZJA_REDEEM_CHECKS
            order.BeforeDispatch=BeforeDispatch;
#endif
            phase = Phase.Order;
            Status = $"已核价第 {ConfirmedCount+1}/{items.Length} 件，单价 {q.Price} 个雕像。";
        }

        private void FinishWindow(long now)
        {
            if (!Same(owner)) { End("角色或区域已变化，未关闭窗口。"); return; }
            if (Gone()) { Closed = true; End(""); return; }
            if (now > until) { End("商店关闭未确认，请自行核对窗口。"); return; }
            if (phase == Phase.VerifyClose) return;
            if (!Owns(shop,npc,out _,out bool stable,out bool popup) || popup)
            { End("当前窗口归属不明，已保留窗口。"); return; }
            if (!stable) return;
            phase = Phase.VerifyClose;
            CloseOwned(shop,npc);
        }
    }

#if !BOZJA_CHECKS
    internal sealed partial class IdolFinish
    {
        private static bool Same(ulong owner) => InventoryPort.Same(owner) &&
            DalamudServices.ClientState.TerritoryType == IdolShop.Zone &&
            !DalamudServices.DutyState.IsDutyStarted && !DalamudServices.Condition[ConditionFlag.InCombat] &&
            DalamudServices.ObjectTable.LocalPlayer is { IsDead: false, CurrentHp: > 0 };

        private static ulong MerchantTarget()
        {
            var t = TargetManager.Target;
            return t != null && t.IsValid() && t.ObjectKind == ObjectKind.EventNpc &&
                t.DataID == IdolShop.Merchant ? t.GameObjectID : 0;
        }

        private static unsafe bool Shown(string name) =>
            BzAddon.TryGetByName(name,out BzGui.AtkUnitBase* a) && a != null && a->IsVisible;

        private static bool OtherWindow() => Shown("SelectYesno") || Shown("SelectString") ||
            Shown("SelectIconString") || Shown("Talk") || Shown("ShopExchangeCurrencyDialog") ||
            Shown("ShopExchangeCurrency") || Shown("ShopExchangeItem") || Shown("Shop");

        private static unsafe uint ActiveWindow() =>
            BzAddon.TryGetByName("InclusionShop",out BzGui.AtkUnitBase* a) &&
            a != null && a->IsVisible && a->IsReady ? a->Id : 0u;

        private static unsafe bool Gone()
        {
            var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInclusionShop.Instance();
            return agent != null && !agent->IsAgentActive() && !Shown("InclusionShop") &&
                !Shown("ShopExchangeItemDialog");
        }

        private static bool Idle() => Gone() && !OtherWindow();

        private static unsafe bool Owns(uint id, ulong target, out int page, out bool stable, out bool popup)
        {
            page = -1; stable = false; popup = Shown("ShopExchangeItemDialog");
            if (id == 0 || target == 0 || MerchantTarget() != target || OtherWindow() ||
                !BzAddon.TryGetByName("InclusionShop",out BzGui.AtkUnitBase* frame) ||
                frame == null || !frame->IsVisible || frame->Id != id) return false;
            var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInclusionShop.Instance();
            if (agent == null || !agent->IsAgentActive() || agent->GetAddonId() != id ||
                agent->Data == null || agent->Data->InclusionShopId != IdolShop.Shop) return false;
            var data = agent->Data;
            page = (data->SelectedCategoryIndex << 16) |
                (data->SelectedSubCategoryTab << 8) | data->SelectedSubCategoryIndex;
            stable = frame->IsReady && data->IsShopReady && !data->NeedsAddonRefresh;
            return true;
        }

        private static unsafe void CloseOwned(uint id, ulong target)
        {
            if (Owns(id,target,out _,out bool ready,out bool popup) && ready && !popup &&
                BzAddon.TryGetByName("InclusionShop",out BzGui.AtkUnitBase* frame) &&
                frame != null && frame->Id == id && frame->IsVisible && frame->IsReady)
                frame->Close(true);
        }
    }
#endif

    private sealed partial class Session
    {
        internal bool ExternalRotation=>config.External(actor);
        internal bool ConfiguredMovement=>config.Move(actor);
        internal string RotationName=>ExternalRotation?"自行输出":"BMR 输出";
        internal string MotionLine
        {
            get
            {
                if(aiRestoring)return "正在归还走位控制";
                if(step==Stage.Fight)
                {
                    string who=aiLocal && aiStage==2 ? "本模块" :
                        aiLocal && aiStage==BmrMovement ? "BMR AI（本模块已让出）" :
                        aiOn ? "BMR AI" : "尚未确认";
                    string special=Selected==Role.Catch && combat.ContactPause
                        ? Round.State switch {
                            Phase.Confirming => " · 正在接刀",
                            Phase.Confirmed => " · 拼刀请用 DR 或手动连按",
                            _ => ""
                        } : "";
                    return $"走位 · {who}    {RotationName}{special}";
                }
                if(step is Stage.Center or Stage.Enter)return "开场走中和选中首领 · 本模块";
                return "走位 · "+(LocalMovement?"本模块":"BMR AI")+"    "+RotationName+"    接刀与开箱 · 本模块";
            }
        }
        private string audit="";
        internal string AuditText=>audit.Length==0?"等待 Omni 库存":audit;
        private void AuditGear(InventoryView v,BozjaLoot.Decision plan)
        {
            int price=0;
            for(uint gear=30142;gear<=30226;gear++)
                if(BozjaLoot.TargetsGear(plan.TargetJobsMask,gear) && v.ProvenAbsent(gear))
                    price+=IdolShop.Cost(gear);
            int balance=v.BagCount(BozjaLoot.Idol)??-1;
            string goal=Helping?"打工，不兑换":plan.Unknown!=0?"请先核对 Omni 库存":
                v.StaleGear(plan.TargetJobsMask)>0?"请先更新所选装备的仓库记录":
                $"还缺 {plan.Missing} 件，需要 {price} 枚雕像";
            audit=$"背包雕像 {balance} 枚 · {goal}";
            Log($"Omni 头身手腿脚缺={string.Join("/",plan.Need)} 可开={string.Join("/",plan.Eligible)} 成本={price} 余额={balance}");
        }
    }

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    // Contents of this character's four ordinary bags only. Do not treat errors as zero.
    internal static class RepairRead
    {
        internal const uint Grade8 = 33916;
        internal static unsafe int? Count(ulong owner)
        {
            if (!InventoryPort.Same(owner)) return null;
            var inventory = BzGame.InventoryManager.Instance();
            if (inventory == null) return null;
            foreach (var op in inventory->PendingOperations) if (!op.IsEmpty) return null;
            int total = 0;
            for (int page = 0; page < 4; ++page)
            {
                var type = (BzInv)((int)BzInv.Inventory1 + page);
                var bag = inventory->GetInventoryContainer(type);
                if (bag == null || bag->Type != type || !bag->IsLoaded ||
                    bag->Size != 35 || bag->Items == null) return null;
                for (int i = 0; i < 35; ++i)
                {
                    var item = bag->Items[i];
                    if (item.IsSymbolic || item.Quantity < 0 ||
                        (item.ItemId == 0) != (item.Quantity == 0)) return null;
                    if (item.ItemId != Grade8) continue;
                    if (item.Flags != 0 || item.Quantity > int.MaxValue - total) return null;
                    total += item.Quantity;
                }
            }
            if (!InventoryPort.Same(owner) || inventory != BzGame.InventoryManager.Instance() ||
                inventory->GetInventoryItemCount(Grade8, false, false, false, 0) != total) return null;
            foreach (var op in inventory->PendingOperations) if (!op.IsEmpty) return null;
            return total;
        }

        internal static unsafe (int pieces,int minimum) Wear(ulong owner)
        {
            if(!InventoryPort.Same(owner))return default;
            var mgr=BzGame.InventoryManager.Instance();
            if(mgr==null)return default;
            var equip=mgr->GetInventoryContainer(BzInv.EquippedItems);
            if(equip==null || !equip->IsLoaded || equip->Type!=BzInv.EquippedItems ||
                equip->Items==null || equip->Size!=14)return default;
            int min=60000,n=0;
            for(int i=0;i<13;i++)
            {
                if(i==5)continue; // belt
                var slot=equip->Items[i];
                if(slot.IsSymbolic)return default;
                if(slot.ItemId==0)continue;
                if(slot.Quantity!=1 || slot.Condition>60000)return default;
                n++;
                min=Math.Min(min,(int)slot.Condition);
            }
            return n>=1 && InventoryPort.Same(owner)?(n,min):default;
        }
    }
    private sealed partial class Session
    {
        private long nextWear;
        internal int? Materials {get;private set;}
        internal int WearPieces {get;private set;}
        internal int MinWear {get;private set;}
        internal string RepairLine {get;private set;}="8级暗物质与耐久待核对";
        internal bool LowWear => WearPieces>0 && MinWear<6000;
        internal string RepairIssue => Materials==0 ? "背包没有8级暗物质，无法用它自修。":
            LowWear ? "装备最低耐久已不足 20%，请检查自动修理。":
            Materials.HasValue && WearPieces>0 && Materials.Value<WearPieces*2 ?
            $"长时间连刷建议备 {WearPieces*2} 个8级暗物质，背包还差 {WearPieces*2-Materials.Value} 个。" : "";
        private void CheckWear(long now)
        {
            if(now<nextWear || use.Pending || jobDeadline!=0 || !use.Restored ||
                jobAtStart!=0 && armed && InventoryPort.Job!=jobAtStart)return;
            nextWear=now+3000;
            var stock=RepairRead.Count(actor);
            var (pieces,min)=RepairRead.Wear(actor);
            if(!stock.HasValue || pieces==0){nextWear=now+750;return;}
            Materials=stock;WearPieces=pieces;MinWear=min;
            RepairLine=$"最低耐久 {min/300.0:0.##}%   ·   8级暗物质 {stock} 个   ·   建议备 {pieces*2} 个";
        }
    }
#endif
#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    private sealed partial class Session
    {
        private RepairLease? autoRepair;
        private bool repairRequested, repairSettling;
        private string lastRepair="", repairSkipped="";
        private string repairOutstanding="",liveRepairNotice="";
        private const string CheckPreviousRepair="上次停用时未确认自动修理开关已归还，请核对原角色的 Omni 自动修理。";
        private const string InitialRepairState="启动刷取后核对 Omni 自动修理，停止时恢复原开关。";
        internal bool HasRepairLease=>Volatile.Read(ref autoRepair)!=null;
        internal string RepairReminder=>Volatile.Read(ref repairOutstanding);
        internal string RepairNotice=>CombineRepairText(RepairReminder,liveRepairNotice);
        internal string RepairReturnNotice=>autoRepair is { Pending:true, MayHaveChanged:true }
            ? AddRepairWarning(RepairReminder,CheckPreviousRepair) : RepairReminder;
        private static string CombineRepairText(string old,string current)=>
            old.Length==0 ? current : current.Length==0 ? old : old+"\n"+current;
        private static string AddRepairWarning(string old,string text)=>
            old.Split('\n').Contains(text) ? old : CombineRepairText(old,text);
        // Hand off text only. A new session never acquires a prior request,
        // recheck token, actor or permission to change the previous switch.
        internal void InheritRepairNotice(string notice)
        {
            if(notice.Length!=0)RememberRepairWarning(notice);
        }
        private void RememberRepairWarning(string notice)
        {
            string prior,updated;
            do
            {
                prior=RepairReminder;
                // Give even identical new warnings a fresh identity. A click
                // for the earlier text cannot dismiss a newer incident.
                updated=new string(AddRepairWarning(prior,notice).AsSpan());
            }
            while(!ReferenceEquals(Interlocked.CompareExchange(ref repairOutstanding,updated,prior),prior));
        }
        internal void ConfirmRepairNotice(string shown)=>
            Interlocked.CompareExchange(ref repairOutstanding,"",shown);
        private long repairCheckAt;
        private int repairEpoch, repairRecheck;
        internal bool CanRecheckRepair => autoRepair is { CanRecheck:true };
        // The draw callback posts an edge only. The framework rechecks ownership.
        internal void RecheckRepair() => Interlocked.Exchange(ref repairRecheck,1);
        internal void RevokeRepairLogin() => Interlocked.Increment(ref repairEpoch);
        internal void InvalidateRepair() => autoRepair?.InvalidateSnapshot();

        // Only the framework thread finalizes a revoked login. No IPC for the next actor.
        internal void DropRepair()
        {
            RevokeRepairLogin();
            Interlocked.Exchange(ref repairRecheck,0);
            liveRepairNotice=repairSkipped="";
            RepairState=InitialRepairState;
            if (autoRepair is { Pending:true } lease)
            {
                var outcome = lease.Abandon(out string reason);
                if (outcome == RepairLease.Result.Uncertain)
                {
                    RememberRepairWarning(reason);
                    DebugOutput.Warn($"[BozjaDuo {Revision}] {reason}");
                }
            }
            autoRepair=null;
            repairRequested=repairSettling=false;
            lastRepair="";
        }

        internal void ReportRepair()
        {
            if (autoRepair is { Pending:true, MayHaveChanged:true })
                DebugOutput.Warn($"[BozjaDuo {Revision}] 停用时自动修理开关尚未确认归还，请检查。");
        }
        internal string RepairState {get;private set;}=InitialRepairState;
        internal bool DrainingRepair => autoRepair is { Pending:true } && repairSettling;
        internal bool SettlingRepair => DrainingRepair && autoRepair is { Deferred:false };
        private bool RepairAllowed()
        {
            if(!config.Repairs(actor))return false;
            repairCheckAt=Now+5000;
            switch(RequirementPanel.DailyRepair())
            {
                case false:return true;
                case true:repairSkipped=RequirementPanel.RepairElsewhere;break;
                default:repairSkipped=RequirementPanel.RepairUnknown;break;
            }
            liveRepairNotice=RepairState=repairSkipped;
            return false;
        }
        private void BeginRepair(InventoryView snapshot)
        {
            if(redeemOnly || !config.Repairs(actor) || !armed || repairRequested || cancelled || snapshot.Character!=actor ||
                !InventoryPort.Same(actor) || !DalamudServices.ClientState.IsLoggedIn ||
                snapshot.Host.Length==0 || mode is not (Mode.Once or Mode.Farm))return;
            repairRequested=true;
            if(autoRepair is { Pending:true } previous)
            {
                // A new play session may proceed, but cannot borrow the old
                // lease or send a second enable while its receipt is outstanding.
                previous.InvalidateSnapshot();
                PollRepair();
                return;
            }
            liveRepairNotice=repairSkipped=lastRepair="";
            RepairState=InitialRepairState;
            if(!RepairAllowed())return;
            ulong owner=actor;
            string host=snapshot.Host;
            int epoch=Volatile.Read(ref repairEpoch);
            bool Same()=>Volatile.Read(ref repairEpoch)==epoch && actor==owner &&
                DalamudServices.ClientState.IsLoggedIn && DalamudServices.PlayerState.IsLoaded &&
                DalamudServices.PlayerState.ContentId==owner && !DalamudServices.IsUnloading;
            var repair=new RepairPublic(owner,host,Same,()=>RepairAllowed() && armed && !cancelled && !repairSettling);
            autoRepair=repair.Create();
            PollRepair();
        }
        private void ReleaseRepair()
        {
            repairRequested=false;
            if(repairSkipped.Length!=0 && liveRepairNotice==repairSkipped)liveRepairNotice="";
            repairSkipped="";
            if(autoRepair is not { Pending:true } lease)return;
            repairSettling=true;
            lease.RequestStop();
            PollRepair();
        }
        internal void PollRepair()
        {
            bool recheck=Interlocked.Exchange(ref repairRecheck,0)!=0;
            if(autoRepair is not { Pending:true } lease)return;
            // Login events revoke the epoch even during drain. A different
            // actor observed without a logout event also ends this lease.
            ulong current=DalamudServices.PlayerState.IsLoaded ? DalamudServices.PlayerState.ContentId : 0;
            if(!DalamudServices.ClientState.IsLoggedIn || current!=0 && current!=actor)
            {DropRepair();return;}
            if(!InventoryPort.Same(actor)){lease.InvalidateSnapshot();return;}
            if(recheck)lease.Recheck();
            bool wanted=!repairSettling && !cancelled && armed && config.Repairs(actor);
            if(wanted && Now>=repairCheckAt)wanted=RepairAllowed();
            var result=lease.Tick(wanted, Now, out string why);
            if(why!="正在核对自动修理状态。")RepairState=why;
            liveRepairNotice=result switch
            {
                RepairLease.Result.Blocked or RepairLease.Result.Deferred => why,
                RepairLease.Result.Waiting when lease.StopRequested=>RepairState,
                _=>repairSkipped
            };
            if(repairSkipped.Length!=0 && result==RepairLease.Result.Blocked)liveRepairNotice=repairSkipped;
            if(result==RepairLease.Result.Uncertain)
            {
                RememberRepairWarning(why);
                RepairState=InitialRepairState;
            }
            if(result!=RepairLease.Result.Waiting && why!=lastRepair)
            {
                Log($"修理 {result} · {why} {RepairLine}");
                lastRepair=why;
            }
            if(lease.Pending && lease.StopRequested)repairSettling=true;
            if(!lease.Pending){repairSettling=false;autoRepair=null;}
        }
    }
#endif

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    // Diagnostic only. Never teleport, use a ticket, change settings or authorize payment.
    internal static partial class CrystariumQuote
    {
        private const uint Target = 133, Zone = 819, Ticket = 7569;

        private static string Point(uint id)
        {
            if (id == 0) return "未读取";
            if (id == Target) return "水晶都 #133";
            try
            {
                if (OmenTools.Interop.Game.Lumina.LuminaGetter.TryGetRow(id, out Lumina.Excel.Sheets.Aetheryte row))
                {
                    var text = row.PlaceName.Value.Name.ToString();
                    if (!string.IsNullOrWhiteSpace(text)) return $"{text} #{id}";
                }
            }
            catch (Exception) { }
            return $"#{id}";
        }

        private static string TicketRule(uint? mode, uint? floor, uint? quote)
        {
            string limit = floor?.ToString() ?? "未知";
            return mode switch
            {
                0 => "每次确认",
                1 => "总是使用，有自动耗券风险",
                2 => "设置为不使用",
                3 => $"金额≥{limit}时确认",
                4 when floor.HasValue && quote.HasValue && quote.Value < floor.Value =>
                    $"金额≥{limit}时自动用券，本次报价低于门槛",
                4 => $"金额≥{limit}时自动用券，有自动耗券风险",
                _ => "设置不明，无法排除自动耗券"
            };
        }

        private static unsafe int? TicketCount()
        {
            var inv = BzGame.InventoryManager.Instance();
            if (inv == null) return null;
            foreach (var op in inv->PendingOperations) if (!op.IsEmpty) return null;
            int total = 0;
            for (int page = 0; page < 4; ++page)
            {
                var type = (BzInv)((int)BzInv.Inventory1 + page);
                var c = inv->GetInventoryContainer(type);
                if (c == null || c->Type != type || !c->IsLoaded || c->Size != 35 || c->Items == null) return null;
                for (int i = 0; i < 35; ++i)
                {
                    var item = c->Items[i];
                    if (item.IsSymbolic || (item.ItemId == 0) != (item.Quantity == 0) || item.Quantity < 0) return null;
                    if (item.ItemId == Ticket) total = checked(total + item.Quantity);
                }
            }
            return inv->GetInventoryItemCount(Ticket, false, false, false, 0) == total ? total : null;
        }

        internal static unsafe string Describe(ulong owner, bool refreshQuote = false)
        {
            try
            {
                if (!InventoryPort.Same(owner) || !DalamudServices.ClientState.IsLoggedIn ||
                    DalamudServices.ObjectTable.LocalPlayer is not { IsDead: false, CurrentHp: > 0 } me ||
                    !me.IsValid()) return "水晶都报价待核实，当前角色未就绪。";
                uint area = DalamudServices.ClientState.TerritoryType;
                var player = BzGame.UI.PlayerState.Instance();
                var state = BzGame.UI.UIState.Instance();
                var tp = BzGame.UI.Telepo.Instance();
                if (player == null || !player->IsLoaded || player->ContentId != owner ||
                    state == null || tp == null) return "水晶都报价待核实，数据尚未加载。";
                uint home = player->HomeAetheryteId;
                bool freeSlot = false;
                foreach (var slot in player->FreeAetheryteIds) freeSlot |= slot == Target;
                bool unlocked = state->IsAetheryteUnlocked(Target);
                var config = DalamudServices.GameConfig;
                uint? mode = config.TryGet(Dalamud.Game.Config.UiConfigOption.TelepoTicketUseType, out uint m) ? m : null;
                uint? floor = config.TryGet(Dalamud.Game.Config.UiConfigOption.TelepoTicketGilSetting, out uint f) ? f : null;
                int? count = TicketCount();

                // The public list's Length refreshes the local quote. Never enumerate that
                // service per frame: its indexer would trigger the same refresh every time.
                bool refresh = refreshQuote && area != Zone && unlocked && !tp->ActiveTeleportRequest &&
                    tp->UseTicketInvoker.AddonId == 0 && InventoryPort.Ready(owner);
                int expected = refresh ? DalamudServices.AetheryteList.Length : -1;
                if (!InventoryPort.Same(owner) || area != DalamudServices.ClientState.TerritoryType ||
                    player != BzGame.UI.PlayerState.Instance() || player->ContentId != owner ||
                    tp != BzGame.UI.Telepo.Instance()) return "角色或区域已变化，已丢弃报价。";
                int n = tp->TeleportList.Count;
                int matches = 0;
                BzGame.UI.TeleportInfo info = default;
                if (n is > 0 and <= 1024 && tp->TeleportList.First != null && (!refresh || n == expected))
                    for (int i = 0; i < n; ++i)
                    {
                        var entry = tp->TeleportList[i];
                        if (entry.AetheryteId != Target) continue;
                        ++matches;
                        info = entry;
                    }
                bool valid = matches == 1 && unlocked && info.TerritoryId == Zone && info.SubIndex == 0 &&
                    info.Ward == 0 && info.Plot == 0 && !info.IsApartment && !info.IsSharedHouse &&
                    !tp->ActiveTeleportRequest && tp->TeleportList.Count == n;
                uint? price = valid ? info.GilCost : null;
                string cost = !valid ? "报价待核实" :
                    $"{(refresh ? "列表报价" : "缓存报价，可能过期")} {price} 金币，" +
                    (info.IsFreeAetheryte && freeSlot && price == 0 ? "免费标记一致" :
                    !info.IsFreeAetheryte && !freeSlot && price > 0 ? "非免费" : "免费状态待核实");
                string route = area == Zone ? "已在水晶都，无需传送" :
                    $"水晶都 #133 {(unlocked ? "已解锁" : "未读取到解锁")}，{cost}";
                return $"{route}。返城点 {Point(home)}，免费槽包含水晶都 {(freeSlot ? "是" : "否")}。" +
                    $"传送网使用券 {count?.ToString() ?? "未知"} 张，{TicketRule(mode, floor, price)}。" +
                    "实际扣费与用券需另核实。";
            }
            catch (Exception ex) { return $"水晶都报价待核实（{ex.GetType().Name}）。"; }
        }
    }
#endif

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    // Only query documented read-only IPC. A missing reply is never an "off".
    private sealed class RequirementPanel
    {
        private long next;
        private bool? dr, qte, leave, repair, commence, treasures, aliases;
        private bool? bmr, original, nav;
        private bool duplicate;
        private static bool? DR(string module)
        {
            try
            {
                var api=DalamudServices.PluginInterface.GetIpcSubscriber<string,bool?>("DailyRoutines.IsModuleEnabled");
                return api.HasFunction?api.InvokeFunc(module):null;
            }
            catch(Exception){return null;}
        }
        // The panel cache can predate a switch. Check again on the framework
        // thread before enabling Omni, including when the panel was never open.
        internal static bool? DailyRepair()
        {
            if(DR("AutoRepair") is bool enabled)return enabled;
            try
            {
                if(!DalamudServices.PluginInterface.InstalledPlugins.Any(
                    p=>p.IsLoaded && p.InternalName=="DailyRoutines"))return false;
            }
            catch(Exception){ }
            return null;
        }
        internal const string RepairElsewhere="DR 自动修理已开启，不再临时开启 Omni。若两处都已开启，请只保留一处。";
        internal const string RepairUnknown="未能确认 DR 自动修理状态，暂不启用 Omni。请在设置的联动页核对。";
        private void Refresh()
        {
            long now=Environment.TickCount64;
            if(now<next)return;
            next=now+2500;
            dr=bmr=original=nav=qte=leave=repair=commence=treasures=aliases=null;
            duplicate=false;
            try
            {
                bool daily=false,other=false,hasNav=false;
                int paths=0;
                foreach(var p in DalamudServices.PluginInterface.InstalledPlugins)
                {
                    if(!p.IsLoaded)continue;
                    daily|=p.InternalName=="DailyRoutines";
                    other|=p.InternalName=="BossMod";
                    if(string.Equals(p.InternalName,Nav.INTERNAL_NAME,StringComparison.OrdinalIgnoreCase)){paths++;hasNav=true;}
                }
                bool ipcReady=hasNav && DalamudServices.PluginInterface.GetIpcSubscriber<bool>("Navex.Nav.IsReady").HasFunction;
                dr=daily;original=other;nav=ipcReady && paths==1;duplicate=paths>1;
            }
            catch(Exception){ }
            if(dr!=false)
            {
                qte=DR("AutoQTE");
                leave=DR("AutoLeaveDuty");repair=DR("AutoRepair");commence=DR("AutoCommenceDuty");
                treasures=DR("AutoOpenTreasures");aliases=DR("CustomizeCommandAlias");
                if(qte!=null)dr=true;
            }
            try{bmr=PluginDependencies.IsBossModRebornEnabled();}catch(Exception){ }
        }
        internal void Home(BozjaDuo owner,Role role,bool party,bool needBmr)
        {
            Refresh();
            if(role!=Role.Damage && qte!=true)
                Note(owner.L(dr==false?"AutoQteNoDr":qte==false?"AutoQteOff":"AutoQteUnknown"));
            if(nav==false)Note(owner.L(duplicate?"DuplicateNav":"NoNav"));
            if(original==true)Note(owner.L("NoOtherBoss"));
            else if(needBmr && bmr==false)Note(owner.L("NeedBmr"));
            if(party && dr==true && aliases!=false)Note(owner.L(aliases==true?"AliasOff":"AliasCheck"));
            if(repair==true)Note(RepairElsewhere);
            else if(dr!=false && repair==null)Note(RepairUnknown);
            if(leave==true || treasures==true || commence==true)
            {
                var conflicts=new List<string>(3);
                if(commence==true)conflicts.Add(owner.L("DrJoin"));
                if(treasures==true)conflicts.Add(owner.L("DrOpen"));
                if(leave==true)conflicts.Add(owner.L("DrLeave"));
                Note(owner.L("DrDisable")+"「"+string.Join("」「",conflicts)+"」。");
            }
        }
        internal void Draw(BozjaDuo owner,string? wear,bool useRotation,bool useAi,bool party)
        {
            Refresh();
            string State(bool? value)=>owner.L(value==true?"DrOn":value==false?"DrOff":"DrUnknown");
            string Item(string key,bool? state)=>owner.L(key)+" "+State(state);
            ImGui.TextWrapped("Navex   "+State(nav));
            ImGui.TextWrapped("BossModReborn   "+(useRotation || useAi?State(bmr):owner.L("BmrOptional")));
            if(!string.IsNullOrWhiteSpace(wear))ImGui.TextWrapped(wear);
            ImGui.Spacing();
            OmniControls.SectionLabel(owner.L("DrTitle")+(dr==false?"   "+owner.L("DrMissing"):""));
            if(dr!=false)
            {
                ImGui.TextWrapped(Item("DrAutoQte",qte)+"    ·    "+Item("DrRepair",repair));
                ImGui.TextWrapped(Item("DrJoin",commence)+"    ·    "+Item("DrLeave",leave));
                ImGui.TextWrapped(Item("DrOpen",treasures));
                if(party)ImGui.TextWrapped(Item("DrAlias",aliases));
                if(repair==true)Note(owner.L("DrRepairHelp"));
            }
            if(qte!=true)Note(owner.L("DrQteHelp"));
        }
    }
#endif

#if (!BOZJA_CHECKS && !BOZJA_HOST_TEST) || BOZJA_REDEEM_CHECKS
    // One actor, one immutable goal, one shop visit. Start at the inn or construct once at 819.
    // No routing, inventory transfers, job changes, party coordination or automatic retries.
    internal sealed class RedeemBatch
    {
        private enum Stage { Start, Inspect, DoubleCheck, Shop, Verify, Done }
        internal System.DateTimeOffset SessionStartedUtc { get; set; }
        private readonly ulong owner;
        private readonly int targets,keep,reserve;
        private readonly Func<bool> allowed;
        private bool execute;
        private bool departure;
        private InventoryView? sourceView;
        private uint[]? sourceItems;
        private int sourceBalance;
        private bool arrivalClaimed;
        internal static RedeemBatch ForDeparture(ulong owner,int targetMask,int keep,int reservedBag,
            Func<bool> allowed) =>
            new RedeemBatch(owner,targetMask,keep,reservedBag,allowed){departure=true};

        // A full departure scan proves remote ownership. Just before spending
        // gil, re-read the local pieces, coffers, idols, job, set and free slots.
        // This never opens a shop, refreshes a grant or issues a second IPC scan.
        internal bool ReadyToDepart(InventoryView stock)
        {
            if(!departure || !PreviewReady || Running || arrivalClaimed || authority==null ||
               stock.Character!=owner || stock.Host!=authority.Host || stock.Revision<authority.Revision ||
               stock.Job!=authority.Job || stock.Set!=authority.Set || stock.TargetJobsMask!=targets ||
               stock.BagCount(BozjaLoot.Idol)!=InitialIdols || !Authorized() || !InventoryPort.Ready(owner))
                return false;
            var live=new InventoryView(owner);
            InventoryPort.Read(live,countsOnly:true);
            return live.Bag.GetValueOrDefault(BozjaLoot.Idol)==InitialIdols &&
                Inspect(stock,live,0,out var items,out var price).Length==0 &&
                price==TotalCost && items.AsSpan().SequenceEqual(list) &&
                InventoryPort.Ready(owner) && Authorized();
        }

        // Call once at the merchant. The preview grants no purchase on its own.
        internal bool BeginArrival(bool execute=false)
        {
            if(!departure || Running || !PreviewReady || arrivalClaimed || authority==null)return false;
            arrivalClaimed=true;PreviewReady=false;departure=false;
            try
            {
                if(!Authorized() || !InventoryPort.Ready(owner))
                { End("到达后角色、授权或背包状态有变，请重新核对");return false; }
                sourceView=authority;sourceItems=list;sourceBalance=InitialIdols;
                first=authority=null;this.execute=execute;
                notBefore=0;stage=Stage.Start;Status="已抵达水晶都，重新核对本人的缺件与雕像";
                return true;
            }
            catch(Exception ex)
            { End($"抵达核实异常（{ex.GetType().Name}），未开始购买");return false; }
        }

        private readonly InventoryProbe probe=new();
        // A single in-flight read belongs to one item and one edge of its order.
        // A row selection can never carry its permission into a confirmation.
        private uint checking;
        private bool checkingConfirmation;
        private long selectedRevision=-1, highestRevision=-1;
        // A failed confirmation or an inconclusive manual review can still expose
        // a newer revision. It never grants permission to place another order.
        private bool CurrentRevision(InventoryView view)
        {
            if(authority==null || view.Character!=owner || view.Host!=authority.Host ||
                view.SnapshotAt.Length==0 || view.Revision<Math.Max(authority.Revision,highestRevision) ||
                view.Revision<probe.HighestFor(owner,authority.Host))return false;
            highestRevision=view.Revision;
            return true;
        }
        private InventoryView? first,authority;
        private uint[] list=[];
        private IdolFinish? payment;
        private Stage stage;
        private int cancelled;
        private long notBefore;
        internal bool Running=>stage!=Stage.Done;
        internal bool Pending=>payment?.Pending==true;
        internal bool Closed=>payment?.Closed==true;
        internal int ConfirmedCount=>payment?.ConfirmedCount??0;
        internal int Spent=>payment?.Spent??0;
        internal int ExpectedCount=>list.Length;
        internal int TotalCost { get; private set; }
        internal int InitialIdols { get; private set; }
        internal uint Current=>payment?.Current??(list.Length>0?list[0]:0);
        internal bool PreviewReady { get; private set; }
        internal bool Succeeded { get; private set; }
        internal string Status { get; private set; }="等待本角色核对雕像和装备";
        internal string Error { get; private set; }="";
        internal string Items=>string.Join("/",list);

        private InventoryView? unchangedReview;
        private long reviewedAt;
        private bool sawChange;
        private bool NeedsConfirmation=>sawChange || payment?.MightHaveCharged==true;
        internal bool CanConfirmNoCharge=>!Running && Pending && unchangedReview!=null && NeedsConfirmation;

        // No menu callbacks, payment, routing or grant renewal. A late, exact
        // debit AND the new local item can reconcile this one terminal order.
        // Negative evidence requires separate full scans of a closed checkout.
        internal bool Review(InventoryView fresh,bool confirmNoCharge,out string detail)
        {
            detail="兑换回执仍待核对，请关闭商店和确认窗口后重新检查。未重发";
            var prior=unchangedReview;
            unchangedReview=null;
            if(Running || !Pending || payment is not {Running:false} stopped || authority==null ||
               Current==0 || ReferenceEquals(fresh,authority) || ReferenceEquals(fresh,first) ||
               InventoryProbe.All.Any(id=>id!=0 && fresh.BagCount(id)==null) || !CurrentRevision(fresh) ||
               !InventoryPort.Ready(owner) || !IdolFinish.ReviewClosed)return false;

            uint item=Current;
            int expected=InitialIdols-Spent,price=IdolShop.Cost(item);
            int held=fresh.Live.GetValueOrDefault(item);
            if(fresh.BagCount(BozjaLoot.Idol) is not int balance || price<=0 ||
               fresh.Live.GetValueOrDefault(BozjaLoot.Idol)!=balance)return false;
            sawChange|=balance!=expected || held!=0;
            var live=new InventoryView(owner);
            try { InventoryPort.Read(live,countsOnly:true); }
            catch(InvalidOperationException){return false;}
            if(live.Live.GetValueOrDefault(item)!=held ||
               live.Bag.GetValueOrDefault(BozjaLoot.Idol)!=balance ||
               live.Live.GetValueOrDefault(BozjaLoot.Idol)!=balance ||
               !InventoryPort.Ready(owner) || !IdolFinish.ReviewClosed)return false;

            bool received=held==1 && balance==expected-price && fresh.VerifiedOwned(item);
            if(!received)
            {
                // The selection itself can be cancelled because a retainer
                // just reported this piece. Remote stock is never delivery.
                // It can only end an unchanged bill after manual confirmation.
                bool stored=held==0 && fresh.BagCount(item)==0 && fresh.CountComplete(item) &&
                    fresh.CountComplete(50573u+(item-30142)/5) && fresh.VerifiedOwned(item);
                sawChange|=stored;
                if(held!=0 || balance!=expected || !(MissingPiece(fresh,item) || stored))
                {
                    detail=$"请核对装备 {item} 和雕像。交易前 {expected} 枚，单价 {price} 枚，现有 {balance} 枚。回执不一致，未重发";
                    return false;
                }
                long now=InventoryPort.Now;
                long quiet=NeedsConfirmation?12_000:1_500;
                bool same=prior!=null && prior.Revision==fresh.Revision &&
                    prior.Host==fresh.Host && prior.Character==fresh.Character &&
                    prior.Total(item)==fresh.Total(item) && now>=reviewedAt;
                if(!same || ReferenceEquals(prior,fresh) || now-reviewedAt<quiet ||
                   NeedsConfirmation && !confirmNoCharge)
                {
                    if(!same)reviewedAt=now;
                    unchangedReview=same?prior:fresh;
                    int seconds=(int)Math.Max(0,(quiet-(now-reviewedAt)+999)/1000);
                    string wait=seconds>0?$"请等 {seconds} 秒后":"请";
                    detail=(stored?$"仓库已有装备 {item}，随身未新增，未见雕像扣款，{wait}":
                                   $"未见装备 {item} 到账或雕像扣款，{wait}")+
                        (NeedsConfirmation?"核实确实未扣款，再点「已核实未扣款，重新检查」":"再次检查库存")+
                        "。不会自动续单";
                    return false;
                }
            }
            if(!stopped.RecordReview(received))return false;
            detail=(received?$"已补记装备 {item} 到账，扣除 {price} 枚雕像":$"装备 {item} 未交易")+
                $"。本批实收 {ConfirmedCount}/{ExpectedCount} 件，实扣 {Spent} 枚。旧批已结束，未续单";
            Status=detail;
            return true;
        }

        // The caller captures the active actor, party/leader, role, immutable goal
        // and grant in allowed(). It must not create a second instance after failure.
        internal RedeemBatch(ulong owner,int targetMask,int keep,int reservedBag,
            Func<bool> allowed,bool execute=false)
        {
            this.owner=owner;targets=targetMask;this.keep=keep;reserve=reservedBag;
            this.allowed=allowed;this.execute=execute;
            if(owner==0 || !BozjaLoot.ValidTargets(targetMask) || keep<0 || reserve is <0 or >140 ||
                allowed==null)End("角色、职业目标或兑换授权无效");
        }

        internal void Cancel()
        {
            Interlocked.Exchange(ref cancelled,1);
            payment?.Cancel();
        }

        internal void DetachForReview()
        {
            Cancel();
            unchangedReview=null;
            payment?.DetachForReview();
            if(Running)End("已切换角色，停止本次兑换");
        }

        private bool Authorized() => Volatile.Read(ref cancelled)==0 && InventoryPort.Same(owner) &&
            AtMerchant() && allowed() && Volatile.Read(ref cancelled)==0;

#if !BOZJA_CHECKS
        private bool AtMerchant() => DalamudServices.ClientState.TerritoryType==(departure?179u:IdolShop.Zone) &&
            !DalamudServices.DutyState.IsDutyStarted && !DalamudServices.Condition[ConditionFlag.InCombat] &&
            DalamudServices.ObjectTable.LocalPlayer is { IsDead:false, IsCasting:false, CurrentHp:>0 } &&
            !LocalPlayerState.Instance().IsMoving;
#else
        private bool AtMerchant()=>w.AtMerchant && w.Zone==(departure?179u:819u);
#endif
        private void End(string message)
        {
            probe.Cancel();
            stage=Stage.Done;
            if(message.Length!=0)
            {
                if(Error.Length==0)Error=message;
                Status=$"{Error} · 已到账 {ConfirmedCount}/{list.Length} 件，已扣 {Spent} 枚"+
                    (Pending?" · 交易待核，禁止重发":"");
            }
        }

        private void BeginScan(Stage next)
        {
            stage=next;
            Status=next==Stage.Verify?"商店已归还，正在完整复核本次到账":
                next==Stage.Inspect?"正在核对本角色全部目标和可用雕像":"正在独立复查每件缺少的装备";
            probe.Begin(owner);
        }

        private bool Permit(uint id)=>execute && stage==Stage.Shop && Authorized() &&
            ConfirmedCount<list.Length && list[ConfirmedCount]==id;

        // A stored coffer is not its contents. Only exactly one Omni retainer
        // coffer can be disregarded, never an unaccounted or usable local one.
        private static bool ClearCoffer(InventoryView scan,uint box) =>
            scan.CountComplete(box) && scan.BagCount(box)==0 && scan.Live.GetValueOrDefault(box)==0 &&
            (scan.Total(box)==0 || scan.Total(box)==1 && scan.RetainerCount(box)==1);

        // The piece lookup alone cannot rule out a stored outfit. An incomplete
        // outfit lookup or a positive lower bound on coffers is not enough.
        private static bool MissingPiece(InventoryView scan,uint id) =>
            scan.Total(id)==0 && !scan.VerifiedOwned(id) && scan.ProvenAbsent(id) &&
            scan.CountComplete(50573u+(id-30142)/5);

        // null means read pending, "" permits this action once. Never wait on
        // the framework thread or query again after a possible debit.
        private string? BeforeDispatch(uint id,bool confirm)
        {
            if(!Permit(id) || authority==null)return "兑换授权已失效";
            uint box=BozjaLoot.Boxes[(id-30142)%5];
            if(checking==0)
            {
                if(probe.Running)return "库存查询尚未结束，已停止兑换";
                checking=id;checkingConfirmation=confirm;
                probe.Check(owner,box,id);
                if(!probe.Running)return "未能启动 Omni 库存核对";
                return null;
            }
            if(checking!=id || checkingConfirmation!=confirm)return "兑换商品或确认步骤已变化";
            probe.Tick();
            if(probe.Running)return null;
            checking=0;
            if(probe.Result is not { } fresh || ReferenceEquals(fresh,authority) || !CurrentRevision(fresh) ||
                fresh.Job!=authority.Job || fresh.Set!=authority.Set ||
                (ConfirmedCount==0 && fresh.Revision!=authority.Revision) ||
                (confirm && fresh.Revision!=selectedRevision))
                return "Omni 查询失败或库存已变化，已停止兑换";
            if(fresh.BagCount(id)!=0 || !MissingPiece(fresh,id) || !ClearCoffer(fresh,box))
                return $"装备 {id} 或同部位装备箱记录已变化，未兑换";
            if(!Permit(id))return "兑换授权已失效";
            var live=new InventoryView(owner);
            InventoryPort.Read(live,countsOnly:true);
            string problem=Inspect(authority,live,ConfirmedCount,out var remaining,out int cost);
            if(problem.Length!=0)return problem;
            if(!list.AsSpan(ConfirmedCount).SequenceEqual(remaining) || cost!=TotalCost-Spent ||
                live.Bag.GetValueOrDefault(BozjaLoot.Idol)!=InitialIdols-Spent)
                return "付款前清单、价格或余额变化，停止本批兑换";
            if(!confirm)selectedRevision=fresh.Revision;
            return Permit(id)?"":"付款前授权已撤销";
        }

        private string Inspect(InventoryView scan,InventoryView live,int paid,out uint[] missing,out int cost)
        {
            missing=[];cost=0;
            if(scan.Character!=owner || live.Character!=owner || scan.Host.Length==0 ||
                scan.Revision<0 || scan.SnapshotAt.Length==0 || scan.Job==0 ||
                scan.Job!=live.Job || scan.Set!=live.Set || scan.TargetJobsMask!=targets ||
                InventoryProbe.All.Any(id=>id!=0 && scan.BagCount(id)==null))
                return "角色、职业或完整扫描未核实";
            if(paid<0 || paid>list.Length)return "已收清单越界";
            int idols=live.Bag.GetValueOrDefault(BozjaLoot.Idol);
            if(idols<0 || live.Live.GetValueOrDefault(BozjaLoot.Idol)!=idols ||
                ReferenceEquals(scan,live) && scan.BagCount(BozjaLoot.Idol)!=idols)
                return "本角色雕像数量不一致";
            var need=new List<uint>();
            for(uint id=30142;id<=30226;id++)
            {
                if(!BozjaLoot.TargetsGear(targets,id))continue;
                int local=live.Live.GetValueOrDefault(id);
                if(list.AsSpan(0,paid).Contains(id))
                {
                    if(local!=1 || ReferenceEquals(scan,live) &&
                        (!scan.VerifiedOwned(id) || !(scan.Total(id)>0)))
                        return $"已兑换装备 {id} 的实物回读异常";
                    continue;
                }
                if(local!=scan.Live.GetValueOrDefault(id))return $"装备 {id} 的实物已变化";
                if(scan.VerifiedOwned(id) && scan.Total(id)>0)continue;
                if(!MissingPiece(scan,id))
                    return $"Omni 未确认缺少装备 {id}，暂不兑换";
                uint box=BozjaLoot.Boxes[(id-30142)%5];
                if(live.Live.GetValueOrDefault(box)!=0 || !ClearCoffer(scan,box))
                    return $"先检查同部位装备箱 {box}";
                int price=IdolShop.Cost(id);
                if(price<=0 || IdolShop.Series(id)==0)return $"装备 {id} 缺少可验证的商店价格";
                need.Add(id);cost=checked(cost+price);
            }
            if(need.Count>0 && (idols<keep || idols-keep<cost))
                return $"持有 {idols} 枚雕像，换齐需要 {cost} 枚";
            if(need.Count>0 && live.BagFree-reserve<need.Count)
                return $"背包空 {live.BagFree} 格，需留 {reserve} 格，换齐需要 {need.Count} 格";
            missing=need.ToArray();
            return "";
        }

        internal void Tick()
        {
            if(!Running)return;
            try
            {
                if(stage==Stage.Shop)
                {
                    var active=payment!;
                    if(!Authorized())Cancel();
                    active.Tick();
                    // A manual confirmation can complete while Omni is still
                    // answering. Discard that read before the next order or scan.
                    if(checking!=0 && (!active.Running || active.Current!=checking))
                    {
                        probe.Cancel();
                        checking=0;
                    }
                    Status=active.Status;
                    if(active.Running)return;
                    if(!active.Succeeded || active.Spent!=TotalCost || ConfirmedCount!=list.Length)
                    { End(active.Error.Length!=0?active.Error:"本批交易或商店归还未核实");return; }
                    if(!Authorized()){End("交易已完成，但授权已结束，请重新检查收藏");return;}
                    BeginScan(Stage.Verify);
                    return;
                }
                if(!Authorized()){End("兑换授权已撤销或角色不在本次核查区域");return;}
                if(stage==Stage.Start)
                {
                    if(!InventoryPort.Ready(owner)){End("角色或背包正在操作，未接管窗口");return;}
                    BeginScan(Stage.Inspect);return;
                }
                if(InventoryPort.Now<notBefore)return;
                probe.Tick();
                if(probe.Running)return;
                if(probe.Result is not { } v)
                { End(probe.Error.Length>0?probe.Error:"未取得本次独立完整库存");return; }
                v.SessionStartedUtc=SessionStartedUtc;
                v.TargetJobsMask=targets;
                if(first!=null && (ReferenceEquals(v,first) || first.Character!=v.Character ||
                    v.Host!=first.Host || v.Job!=first.Job || v.Set!=first.Set ||
                    (stage==Stage.Verify?v.Revision<first.Revision:v.Revision!=first.Revision)))
                { End("两次核实之间角色、宿主、职业或库存代次发生变化");return; }
                string why=Inspect(v,v,ConfirmedCount,out var items,out var price);
                if(why.Length!=0){End(why);return;}
                int balance=v.Bag.GetValueOrDefault(BozjaLoot.Idol);
                if(stage==Stage.Inspect)
                {
                    if(sourceView!=null && (v.Host!=sourceView.Host || v.Revision<sourceView.Revision ||
                        v.Job!=sourceView.Job || v.Set!=sourceView.Set || balance!=sourceBalance ||
                        sourceItems==null || !items.AsSpan().SequenceEqual(sourceItems)))
                    { End("跨区后宿主、职业、缺件清单或余额改变，未购买");return; }
                    first=v;list=items;InitialIdols=balance;TotalCost=price;
                    notBefore=InventoryPort.Now+350;
                    BeginScan(Stage.DoubleCheck);return;
                }
                if(stage==Stage.Verify)
                {
                    if(ReferenceEquals(v,authority) || v.Revision<selectedRevision || items.Length!=0 || balance!=InitialIdols-Spent ||
                        !Authorized()){End("交易后实物、余额或授权不一致，请核对背包");return;}
                    Succeeded=true;
                    Status=$"已归还商店并核实 {ConfirmedCount} 件到账，消耗 {Spent} 枚，剩余 {balance} 枚";
                    End("");return;
                }
                if(!items.AsSpan().SequenceEqual(list) || price!=TotalCost || balance!=InitialIdols ||
                    !Authorized()){End("两次完整复核的缺件、余额或授权不一致");return;}
                if(items.Length==0){Status="所选职业的装备均已核实，无需兑换";End("");return;}
                Status=$"缺 {items.Length} 件，需 {price} 枚雕像，持有 {balance} 枚";
                if(departure)
                {
                    authority=v;PreviewReady=true;Status+=" · 旅馆已核实，抵达后须复查";End("");return;
                }
                if(!execute){PreviewReady=true;Status+=" · 仅预览，未打开商店";End("");return;}
                if(!InventoryPort.Ready(owner)){End("即将兑换时背包或角色状态变化");return;}
                authority=v;
                stage=Stage.Shop;
                payment=new IdolFinish(owner,list,InitialIdols,Permit){BeforeDispatch=BeforeDispatch};
            }
            catch(Exception ex)
            {
                Cancel();
                if(Error.Length==0)Error=$"兑换核实异常（{ex.GetType().Name}），禁止重发";
                if(payment?.Running==true)
                {
                    payment.Tick();
                    if(payment.Running){Status=Error+"，正在核对已提交交易";return;}
                }
                End(Error);
            }
        }
    }
#endif

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    // Never changes favorites, Return point or ticket settings. No dialog is accepted.
    internal static partial class CrystariumQuote
    {
        internal static unsafe bool Purse(ulong owner, out IdolFare.Purse bag)
        {
            bag = default;
            var inv = BzGame.InventoryManager.Instance();
            if (!InventoryPort.Same(owner) || inv == null) return false;
            var before = inv->GetGil();
            if (TicketCount() is not int tickets || inv != BzGame.InventoryManager.Instance() ||
                before != inv->GetGil() || !InventoryPort.Same(owner)) return false;
            bag = new(before, tickets);
            return true;
        }

        internal static unsafe bool Inspect(ulong owner, bool back, out IdolFare.Quote q)
        {
            q = default;
            if (!InventoryPort.Ready(owner) || !DalamudServices.ClientState.IsLoggedIn) return false;
            uint point = back ? 2u : Target, start = DalamudServices.ClientState.TerritoryType;
            var ps = BzGame.UI.PlayerState.Instance();
            var ui = BzGame.UI.UIState.Instance();
            var tp = BzGame.UI.Telepo.Instance();
            if (ps == null || !ps->IsLoaded || ps->ContentId != owner || ui == null || tp == null ||
                !ui->IsAetheryteUnlocked(point) || tp->ActiveTeleportRequest ||
                tp->UseTicketInvoker.AddonId != 0) return false;
            bool free = false;
            foreach (var id in ps->FreeAetheryteIds) free |= id == point;
            var cfg = DalamudServices.GameConfig;
            uint? mode = cfg.TryGet(Dalamud.Game.Config.UiConfigOption.TelepoTicketUseType, out uint m) ? m : null;
            uint? floor = cfg.TryGet(Dalamud.Game.Config.UiConfigOption.TelepoTicketGilSetting, out uint f) ? f : null;
            int n = DalamudServices.AetheryteList.Length;
            if (!InventoryPort.Same(owner) || start != DalamudServices.ClientState.TerritoryType ||
                tp != BzGame.UI.Telepo.Instance() || ps != BzGame.UI.PlayerState.Instance() ||
                n is <= 0 or > 1024 || n != tp->TeleportList.Count || tp->TeleportList.First == null) return false;
            BzGame.UI.TeleportInfo found = default;
            int matches = 0;
            for (int i = 0; i < n; ++i)
            {
                var row = tp->TeleportList[i];
                if (row.AetheryteId == point) { ++matches; found = row; }
            }
            if (tp->TeleportList.Count != n || tp->ActiveTeleportRequest ||
                tp->UseTicketInvoker.AddonId != 0 || !Purse(owner, out var bag)) return false;
            q = new(start, point, found.TerritoryId, found.GilCost, free, found.IsFreeAetheryte, matches,
                found.SubIndex == 0 && found.Ward == 0 && found.Plot == 0 && !found.IsSharedHouse &&
                !found.IsApartment, true, true, mode, floor, bag);
            return true;
        }
    }
#endif

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    // Optional single trip on foot. Never opens a shop or chooses a teleport.
    // The Session owns authorization and must cancel before a zone/owner change.
    internal sealed class IdolWalk(ulong owner, IGame game, bool back, bool approach)
    {
        internal enum Result { Waiting, Arrived, Stopped }
        private static int serial = Random.Shared.Next(8192);
        private ulong npc;
        private Vector3 target, origin, prefix;
        private long deadline, progressUntil;
        private Vector3 progressFrom;
        private CancellationTokenSource? token;
        private Task<List<Vector3>>? query;
        private Vector3[]? issued;
        private int consumed;
        private bool sent, claimed, prefixAllowed, busy, cancelled, ended;
        private string reason = "";

        private static bool Finite(Vector3 p) =>
            float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);

        private uint Area => back ? IdolFare.Gridania : IdolFare.Crystarium;
        internal static IGameObject? Seller(bool back, out bool ambiguous)
        {
            ambiguous = false;
            IGameObject? found = null;
            foreach (var obj in DalamudServices.ObjectTable)
            {
                if (obj == null || !obj.IsValid() || obj.ObjectKind != ObjectKind.EventNpc ||
                    obj.DataID != (back ? IdolFare.Agent : IdolFare.Seller) || !obj.IsTargetable || obj.GameObjectID == 0 || !Finite(obj.Position))
                    continue;
                if (found != null) { ambiguous = true; return null; }
                found = obj;
            }
            return found;
        }

        // The first read must match the complete issued route. Thereafter only
        // consumed leading waypoints may disappear. Never reclaim a lost route.
        private bool Track(bool first)
        {
            if (!sent || issued == null || (!first && !claimed)) return false;
            claimed = false;
            if (game.PendingRoute) return false;
            var path = game.CurrentPath;
            if (path == null) return false;
            if (path.Count == 0) { issued = null; return !first; }
            int extra = prefixAllowed && path.Count == issued.Length + 1 && path[0] == prefix ? 1 : 0;
            if (extra == 0) prefixAllowed = false;
            int skip = issued.Length - path.Count + extra;
            if (skip < consumed || (first && skip != 0)) return false;
            for (int i = extra; i < path.Count; i++)
                if (path[i] != issued[i - extra + skip]) return false;
            consumed = skip;
            return claimed = true;
        }

        private bool Release()
        {
            try
            {
                if (token != null) { token.Cancel(); token.Dispose(); token = null; }
                if (issued == null) return true;
                if (!InventoryPort.Same(owner) || DalamudServices.ClientState.TerritoryType != Area ||
                    !Track(false)) return false;
                if (issued == null) return true;
                if (game.PendingRoute) return false;
                claimed = false;
                issued = null;
                game.Stop();
                return game.CurrentPath is { Count: 0 } && !game.PendingRoute;
            }
            catch (Exception) { return false; }
        }

        internal bool Cancel()
        {
            cancelled = true;
            if (busy) return false;
            if (!ended) End("已停止前往商人。", false, out _);
            return issued == null && !releaseFailed;
        }
        private bool releaseFailed;
        private Result End(string text, bool arrived, out string why)
        {
            ended = true;
            releaseFailed = !Release();
            if (arrived && !releaseFailed && !game.CanWalk)
            {
                why = reason = "到达商人附近，但导航仍未空闲。";
                return Result.Stopped;
            }
            why = reason = releaseFailed ? "无法确认导航归还，未接管其他路线。" : text;
            return arrived && !cancelled && !releaseFailed ? Result.Arrived : Result.Stopped;
        }

        internal Result Tick(Func<bool> authorized, out string why)
        {
            if (ended) { why = reason; return Result.Stopped; }
            if (busy) { why = "正在核实步行路线。"; return Result.Waiting; }
            busy = true;
            try { return Advance(authorized, out why); }
            catch (Exception ex) { return End($"步行路线异常（{ex.GetType().Name}）。", false, out why); }
            finally { busy = false; if (cancelled && !ended) Cancel(); }
        }

        private Result Advance(Func<bool> authorized, out string why)
        {
            if (cancelled || !authorized() || !InventoryPort.Ready(owner) ||
                DalamudServices.ClientState.TerritoryType != Area ||
                DalamudServices.ObjectTable.LocalPlayer is not { } me || !me.IsValid() || !Finite(me.Position))
                return End("角色、区域或步行授权已变化。", false, out why);
            var here = me.Position;
            var merchant = Seller(back, out bool ambiguous);
            if (ambiguous) return End("同编号目标重复，已停止步行。", false, out why);
            if (approach && merchant != null)
                return End("已看见目标，准备按实物位置靠近。", true, out why);
            if (!approach && (merchant == null ||
                (npc != 0 && (npc != merchant.GameObjectID || merchant.Position != target))))
                return End("无法确认同一位目标，已停止步行。", false, out why);
            // Static coordinates are staging hints only. No interaction uses these points.
            var destination = approach
                ? back ? new Vector3(23.6972f, -8.07207f, 100.084f)
                       : new Vector3(-51.22f, here.Y, 30.73f)
                : merchant!.Position;
            long now = InventoryPort.Now;
            if (npc != 0 && now >= deadline) return End("步行超时，未重发。", false, out why);
            if (Vector3.DistanceSquared(here, approach && npc != 0 ? target : destination) <= 12.25f && (approach || merchant!.IsReachable()))
                return End("已到达本段步行目的地。", true, out why);
            why = back ? "正在步行前往栖木旅馆接待员。" : "正在步行前往莫雯商会商人。";
            if (sent)
            {
                if (!Track(false)) return End("导航路径已变化，停止本次行程。", false, out why);
                if (issued == null) return End("导航结束，尚未到达目标。", false, out why);
                if (Vector3.DistanceSquared(progressFrom, here) >= .25f)
                { progressFrom = here; progressUntil = now + 5000; }
                if (now >= progressUntil) return End("步行途中停滞，已中止。", false, out why);
                return Result.Waiting;
            }
            if (query == null)
            {
                npc = approach ? ulong.MaxValue : merchant!.GameObjectID;
                origin = here;
                target = destination;
                if (Vector3.DistanceSquared(here, target) > 120 * 120 || !game.CanWalk || !Nav.IsNavReady ||
                    Nav.QueryNearestPointReachable(target, 2f, approach ? 7f : 2f) is not { } end || !Finite(end) ||
                    Vector3.DistanceSquared(end, target) > (approach ? 49f : 6.25f))
                    return End("未找到附近可用的步行路线。", false, out why);
                if (approach) target = end;
                deadline = now + 8000;
                token = new();
                query = Nav.PathfindCancelable(origin, end, false, token.Token);
                if (query == null) return End("导航查询不可用。", false, out why);
                _ = query.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return Result.Waiting;
            }
            if (!query.IsCompleted) return Result.Waiting;
            if (!query.IsCompletedSuccessfully || query.Result is not { Count: >= 1 and <= 256 } path ||
                Vector3.DistanceSquared(origin, here) > 1 || path.Any(p => !Finite(p)) ||
                Vector3.DistanceSquared(path[^1], target) > 6.25f)
                return End("步行路线无效或角色已移动。", false, out why);
            float length = 0;
            var prev = here;
            foreach (var next in path) { length += Vector3.Distance(prev, next); prev = next; }
            if (!(length <= 200) || !Nav.IsNavReady || !game.CanWalk || !authorized() || cancelled ||
                !InventoryPort.Ready(owner) || DalamudServices.ClientState.TerritoryType != Area ||
                (!approach && (Seller(back, out _) is not { } check || check.GameObjectID != npc || check.Position != target)))
                return End("步行路线或授权已变化。", false, out why);
            token?.Dispose();
            token = null;
            // Navex returns only computed step endpoints without a synthetic final segment.
            var route = new List<Vector3>(path);
            var mark = route[^1];
            mark.Y = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(mark.Y) +
                1 + (Interlocked.Increment(ref serial) & 8191));
            if (!Finite(mark)) return End("导航终点异常。", false, out why);
            route[^1] = mark;
            if (cancelled || !authorized() || cancelled)
                return End("开始步行前队伍或授权已变化，未发送路线。", false, out why);
            prefix = here;
            prefixAllowed = true;
            issued = route.ToArray();
            progressFrom = here;
            progressUntil = now + 5000;
            deadline = now + 45000;
            sent = true;
            try { Nav.PathfindWithPath(route, false, 0.25f); }
            finally { Track(true); }
            if (!claimed || cancelled) return End("未确认本次步行路径，未重发。", false, out why);
            return Result.Waiting;
        }
    }
#endif

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    // One local leg, owned by one framework session. Never re-created after a rejection.
    internal sealed class IdolTravel(ulong owner, bool back, uint gilLimit = 0)
    {
        internal enum Result { Waiting, Merchant, Reception, Room, Stopped }
        private readonly IGame game = new Game();
        private readonly long deadline = InventoryPort.Now + 135_000;
        // Allow a full active-party publication interval (190 ms) before the
        // final read. A stop queued on a peer may run after us on this frame.
        private readonly long checkAfter = InventoryPort.Now + 200;
        private uint start;
        private uint Area => back ? IdolFare.Gridania : IdolFare.Crystarium;
        private bool requested, paid, approach, staged, entered, processing, stopped, terminal;
        private long until, steady, waitUntil, probe;
        private IdolFare.Quote quote;
        private IdolWalk? walk;
        private readonly IdolFare.SellerArrival sellerArrival = new();
        internal Func<bool>? VerifyFare { get; init; }
        internal uint? Charged => paid ? quote.Price : null;
        internal string Status { get; private set; } = "正在确认行程";
        internal bool InFlight => requested && !paid;
        internal bool Cancel()
        {
            stopped = true;
            return (walk?.Cancel() ?? true) && !InFlight && !entered;
        }
        private Result End(string text, Result result = Result.Stopped)
        {
            terminal = true;
            if (walk?.Cancel() == false) text += "，导航归还未核实";
            if (InFlight) text += "，传送结果或实际扣费尚未核实，未重发";
            Status = text;
            return result;
        }
        private static unsafe bool Dialog()
        {
            foreach (var key in Windows)
                if (BzAddon.TryGetByName(key, out BzGui.AtkUnitBase* window) &&
                    window != null && window->IsVisible) return true;
            return false;
        }
        private static readonly string[] Windows = { "SelectYesno", "SelectIconString", "SelectString", "Talk",
            "Teleport", "TeleportTown", "InclusionShop", "ShopExchangeItem", "ShopExchangeItemDialog",
            "ShopExchangeCurrencyDialog", "ContentsFinderConfirm", "RetainerList", "MiragePrismPrismBox" };
        private bool Active(Func<bool> permit) => !stopped && !terminal && owner != 0 &&
            InventoryPort.Same(owner) && !Game.Combat && !DalamudServices.DutyState.IsDutyStarted &&
            !DalamudServices.ClientState.IsPvP && DalamudServices.ClientState.IsLoggedIn &&
            permit() && !stopped;
        internal Result Tick(Func<bool> permit)
        {
            if (stopped || terminal) return Result.Stopped;
            if (processing) return Result.Waiting;
            processing = true;
            try { return Advance(permit); }
            catch (Exception e) { return End("行程核查异常 · " + e.GetType().Name); }
            finally { processing = false; }
        }
        private unsafe Result Advance(Func<bool> permit)
        {
            long now = InventoryPort.Now;
            if (now >= deadline) return End("行程超时");
            // During a teleport already issued by us the roster may disappear.
            // This is a bounded, read-only wait. A missing leader never grants
            // permission to pay, walk, interact with the seller or start a bill.
            if (InFlight && !Game.Party().HasLeader)
            {
                if (now >= until) return End("传送后未能核实原队伍");
                Status = "已请求传送，等待原队伍恢复";
                return Result.Waiting;
            }
            if (!Active(permit)) return End("本次行程授权已撤销或角色状态改变");
            uint zone = DalamudServices.ClientState.TerritoryType;
            if (entered)
            {
                if (zone == IdolFare.Inn && InventoryPort.Ready(owner))
                { entered = false; return End("已确认回到栖木旅馆", Result.Room); }
                if (zone != IdolFare.Gridania && zone != IdolFare.Inn)
                    return End("旅馆交互后区域不符");
                if (now >= until || Dialog())
                    return End("已到旅馆接待员身边，出现对话或尚未确认入住，未代选", Result.Reception);
                return Result.Waiting;
            }
            if (Dialog()) return End("已有对话或其他窗口，未代为操作");
            if (now < checkAfter) return Result.Waiting;
            if (start == 0)
            {
                if (zone != Area && zone != (back ? IdolFare.Crystarium : IdolFare.Inn))
                    return End("起点不符合本次行程");
                start = zone;
                if (!InventoryPort.Ready(owner) || !game.CanWalk) return End("角色正忙、已有导航或导航不可用");
            }
            if (!IdolFare.AllowedZone(start, zone, back, requested)) return End("行程中区域与预期不符");
            if (start != Area && !requested)
            {
                if (!CrystariumQuote.Inspect(owner, back, out quote)) return End("未能获取本角色的实时传送报价");
                if (!IdolFare.Permit(quote, back, gilLimit, out string why)) return End(why);
                if (!Active(permit) || Dialog() || !game.CanWalk ||
                    !CrystariumQuote.Inspect(owner, back, out var fresh) || quote != fresh)
                    return End("即将传送时角色、授权、路径或费用发生变化");
                if (VerifyFare?.Invoke()!=true)
                    return End("队伍、职业、套装、装备、雕像或背包空位已变化，未发起传送");
                var tp = BzGame.UI.Telepo.Instance();
                if (tp == null || tp->ActiveTeleportRequest || tp->UseTicketInvoker.AddonId != 0 ||
                    !Active(permit) || DalamudServices.ClientState.TerritoryType != start)
                    return End("传送条件变化，未发起");
                requested = true;
                until = now + 45_000;
                Status = why + "，等待到达并核实扣费";
                if (!tp->Teleport(quote.Point, 0)) return End("传送未受理");
                return Result.Waiting;
            }
            if (requested && !paid)
            {
                if (now >= until) return End("传送或费用回读超时");
                if (zone == start) return Result.Waiting;
                if (!InventoryPort.Ready(owner) || !CrystariumQuote.Purse(owner, out var bag) ||
                    !IdolFare.Settled(quote, zone, bag))
                { steady = 0; Status = "已到目的地，等待金币和传送网使用券回读"; return Result.Waiting; }
                if (steady == 0) steady = now;
                if (now - steady < 400) return Result.Waiting;
                paid = true;
            }
            if (zone != Area) return End("离开预定目的地");
            if (walk == null && !sellerArrival.Pending)
            {
                if (waitUntil == 0) waitUntil = now + 25_000;
                if (now >= waitUntil) return End("等待地图载入或查找目标超时");
                if (now < probe) return Result.Waiting;
                probe = now + 250;
                if (!InventoryPort.Ready(owner) || !Nav.IsNavReady)
                { Status = "等待目的地载入"; return Result.Waiting; }
                if (!game.CanWalk) return End("检测到其他路线或无法确认导航空闲");
                var npc = IdolWalk.Seller(back, out bool ambiguous);
                if (ambiguous) return End("同编号目标不唯一");
                approach = npc == null;
                if (approach && !IdolFare.CanApproach(staged, now, waitUntil))
                { Status = "等待目标进入可见范围"; return Result.Waiting; }
                walk = new(owner, game, back, approach);
            }
            if (walk != null)
            {
                var op = walk.Tick(() => Active(permit) && !Dialog(), out var message);
                Status = message;
                if (op == IdolWalk.Result.Stopped) return End(message);
                if (op == IdolWalk.Result.Waiting) return Result.Waiting;
                walk = null;
                if (approach)
                {
                    staged = true;
                    waitUntil = now + 5500;
                    return Result.Waiting;
                }
            }
            if (!Active(permit) || !InventoryPort.Ready(owner) || !game.CanWalk || Dialog() ||
                DalamudServices.ClientState.TerritoryType != Area ||
                DalamudServices.ObjectTable.LocalPlayer is not { } me || !me.IsValid() ||
                IdolWalk.Seller(back, out _) is not { } dst || !dst.IsReachable() ||
                !(Vector3.DistanceSquared(me.Position, dst.Position) <= 12.25f))
                return End("目标或授权已变化，未交互");
            if (!back)
            {
                if (me.IsCasting) return End("抵达时角色正在读条，未开始兑换");
                var state = sellerArrival.Observe(dst.GameObjectID, now, LocalPlayerState.Instance().IsMoving);
                if (state == IdolFare.SellerArrival.Result.Stopped) return End("商人目标变化或未能站稳，未开始兑换");
                if (state == IdolFare.SellerArrival.Result.Waiting)
                { Status = "已归还导航，等待在同一商人身边站稳"; return Result.Waiting; }
                return End("已确认到达莫雯商会的商人身边", Result.Merchant);
            }
            var selector = BzGame.Event.EventHandlerSelector.Instance();
            if (selector == null || selector->Target != null || !Active(permit) || !dst.IsValid() ||
                !dst.IsTargetable || dst.DataID != IdolFare.Agent || !dst.IsReachable() || Dialog())
                return End("旅馆接待员交互条件不符");
            entered = true;
            until = now + 15_000;
            Status = "已请求栖木旅馆接待员，等待区域 179 回执";
            if (!dst.Interact()) return End("已到旅馆接待员身旁，交互未受理", Result.Reception);
            return Result.Waiting;
        }
    }
#endif

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    private sealed partial class Session
    {
        private IdolTravel? trip;
        private Func<bool>? tripPermission;
        private Action? tripArrived;
        private bool tripBack;

        // The owner binds a single authorized plan to this trip. Arrival grants no purchase rights.
        private bool StartIdolTravel(bool back, uint gilLimit, Func<bool> authorized, Func<bool> verifyFare, Action arrived)
        {
            // Only this player's pre-checked payment may take over its own
            // Ready stage. Keep the active party cursor for a final withdrawal.
            var source = fareBill;
            bool handoff = !back && channelTrip && armed && mode == Mode.Farm && step == Stage.Ready &&
                source != null && me.Has(RedemptionVote.Offer) &&
                redeemThisRun && ReferenceEquals(authorized, redemptionGrant);
            if (actor == 0 || Busy || (Active || armed) && !handoff || Helping || cancelled || trip != null ||
                combat.Running || combat.PendingRelease || Round.Active || use.Pending || !use.Restored ||
                !InventoryPort.Ready(actor) || !authorized() || cancelled) return false;
            var owner = actor;
            tripBack = back;
            tripPermission = () => actor == owner && !cancelled && !Helping &&
                (!armed || handoff && channelTrip && ReferenceEquals(source, fareBill) && step == Stage.Inspect) &&
                !Busy && !combat.Running && !combat.PendingRelease && !Round.Active && authorized();
            tripArrived = arrived;
            trip = new(owner, back, gilLimit) { VerifyFare = verifyFare };
            Go(Stage.Inspect, back ? "正在返回栖木旅馆" : "正在前往莫雯商会的商人", 140_000);
            return true;
        }

        private void CancelIdolTravel()
        {
            var current = trip;
            trip = null; tripPermission = null; tripArrived = null;
            if (current != null && !current.Cancel())
                Log("已撤回行程授权，传送、旅馆交互或导航归还尚未确认", true);
        }

        private void AdvanceIdolTravel()
        {
            if (trip is not { } current || tripPermission is not { } allowed || tripArrived is not { } onArrival)
            { Halt("行程凭据缺失"); return; }
            if (channelTrip && !FareWitness(Now)) return;
            var result = current.Tick(allowed);
            if (!ReferenceEquals(current, trip)) return;
            if (channelTrip && current.InFlight && result == IdolTravel.Result.Waiting) ReleaseChannelFare();
            Message = current.Status;
            if (result == IdolTravel.Result.Waiting) return;
            bool ok = result == (tripBack ? IdolTravel.Result.Room : IdolTravel.Result.Merchant);
            var receipt = current.Charged is uint spent ? $"，实际金币差额 {spent}" : "";
            bool stillAllowed;
            try { stillAllowed = ok && allowed() && !cancelled; }
            catch (Exception) { stillAllowed = false; }
            if (!stillAllowed)
            { Halt((ok ? "到达后已撤回行程授权" : Message) + receipt); return; }
            trip = null; tripPermission = null; tripArrived = null;
            Finish(Message + receipt);
            try { onArrival(); }
            catch (Exception ex) { Halt("到达后复核失败 · " + ex.GetType().Name); }
        }
    }
#endif

#if !BOZJA_CHECKS && !BOZJA_HOST_TEST
    private sealed partial class Session
    {
        // Only the current local start command can authorize that run. No address, invite,
        // grant or transaction is saved to Settings or accepted from a peer.
        internal bool RedeemChoice=true;
        private bool redeemThisRun, redeemArrived, redeemStarting;
        private string voucherNote="";
        private RedeemBatch? voucher;
        private int voucherCount, voucherPrice;
        private long[] redemptionEpochs=[];
        private long redemptionDeadline;
        private int previousPaid;
        private InventoryView? approvedStock;
        private Rewards.Result? approvedReward;
        private InventoryProbe? departureScan;
        private Team? departureTeam;
        private uint[] departureJobs=[];
        private uint? approvedFare;
        private Func<bool>? reviewGrant,redemptionGrant;
        internal string ExchangeNote=>voucherNote;
        private bool ReceiptInFlight=>voucher is {Running:true};
        internal bool VoucherNeedsReview=>voucher is {Running:false,Pending:true};
        internal bool VoucherCanConfirmNoCharge=>VoucherNeedsReview && voucher!.CanConfirmNoCharge;

        // Only a new, user-requested full inventory scan calls this. Closing the
        // old batch never resumes it and cannot grant a new trip or purchase.
        private bool ReviewVoucher(InventoryView fresh,out string detail,bool confirmNoCharge=false)
        {
            if(voucher is not {Running:false,Pending:true} bill || armed || cancelled ||
               trip!=null || redeemStarting || redeemArrived || fresh.Character!=actor)
            {detail="当前无法核对这笔兑换，未发出新请求";return false;}
            bool done=bill.Review(fresh,confirmNoCharge,out detail);
            voucherNote=detail;
            if(done)
            {
                previousPaid=bill.ConfirmedCount;
                CancelVouchers();
                voucher=null;
            }
            Log(detail,true);
            return done;
        }
        private void CancelVouchers()
        {
            redeemThisRun=false;redeemStarting=false;reviewGrant=redemptionGrant=null;redeemArrived=false;
            redemptionEpochs=[];
            departureScan?.Cancel();departureScan=null;departureTeam=null;
            approvedStock=null;approvedReward=null;
            approvedFare=null;voucher?.Cancel();
        }
        private void ConfigureVouchers(string cmd)
        {
            CancelVouchers();
            voucher=null;redeemArrived=false;voucherNote="";previousPaid=0;
            redeemThisRun=!Helping && cmd=="farm redeem";
        }
        // Only defer the next-duty space check. The ordinary queue still sees LowSpace,
        // and the personal preview, arrival audit and each order recheck actual free slots.
        private bool CanPreviewInsteadOfQueue(InventoryView v,int missing) =>
            redeemThisRun && !Helping && mode==Mode.Farm && armed && !cancelled &&
            !me.Has(Signal.LastRun) && DalamudServices.ClientState.TerritoryType==179 &&
            missing>0 && v.BagFree-reserve>=missing;
        private bool CanReview(InventoryView v,Rewards.Result reward,int missing) =>
            redeemThisRun && !Helping && mode==Mode.Farm && armed && !cancelled &&
            !me.Has(Signal.LastRun) && missing>0 && !reward.Complete &&
            v.Host.Length!=0 && v.Revision>=0 && FullyFunded(v,reward,missing);

        // A different missing piece can cost exactly the same. Bind the independent
        // preview to the selected Omni items and balance, not just a count and price.
        private bool MatchesBill(InventoryView stock,RedeemBatch bill)
        {
            if(!bill.PreviewReady || bill.Error.Length!=0 || bill.Pending || bill.Running ||
                bill.Spent!=0 || bill.ConfirmedCount!=0 || bill.ExpectedCount!=voucherCount ||
                bill.TotalCost!=voucherPrice || stock.BagCount(BozjaLoot.Idol)!=bill.InitialIdols)
                return false;
            var missing=Enumerable.Range(30142,85).Select(id=>(uint)id).Where(id=>
                BozjaLoot.TargetsGear(stock.TargetJobsMask,id) && stock.ProvenAbsent(id));
            return string.Join("/",missing)==bill.Items;
        }
        private bool TryPreview(InventoryView v,Rewards.Result reward)
        {
            if(redeemStarting || redeemArrived || ReceiptInFlight || voucher is {Pending:true} ||
                trip!=null || departureScan!=null)return true;
            voucher=null;reviewGrant=redemptionGrant=null;approvedFare=null;
            approvedStock=null;approvedReward=null;redemptionEpochs=[];
            if(!redeemThisRun || Helping || mode!=Mode.Farm || !armed || cancelled ||
                me.Has(Signal.LastRun) || !me.Has(Signal.InventoryKnown) || me.Missing<0)return false;
            if(me.Missing==0)
            {
                voucherNote=reward.Complete?"本人目标已核实，无需兑换":"请刷新 Omni 库存，未兑换";
                return false;
            }
            if(!CanReview(v,reward,me.Missing) || reward.ExchangeCost is not int price)return false;
            if(!CanPreviewInsteadOfQueue(v,me.Missing))
            {
                voucherNote=DalamudServices.ClientState.TerritoryType!=179
                    ? "雕像已够，请在栖木旅馆开始兑换。"
                    : $"雕像已够，换齐还要腾 {me.Missing+reserve-v.BagFree} 格。";
                if(me.Has(RedemptionVote.Only) || me.Has(Signal.LowSpace))
                {Halt(voucherNote);return true;}
                // Another party member may still need a duty. An affordable list
                // can veto our own request, but only a preview grants an Offer.
                me.Flags|=RedemptionVote.Funded;
                return false;
            }
            var original=actor;
            var target=v.TargetJobsMask;
            var keep=EffectiveKeep;
            var saved=reserve;
            var seq=me.Sequence;
            var group=bound;
            bool Allowed()
            {
                if(!redeemThisRun || cancelled || actor==0 || actor!=original || me.Sequence!=seq ||
                    me.Has(Signal.LastRun) || Helping || EffectiveKeep!=keep ||
                    saved!=Math.Clamp(config.Reserve,0,100) || target!=config.TargetJobsFor(original) ||
                    !InventoryPort.Same(original))return false;
                var current=Game.Party();
                return current.HasLeader && current.Self==original &&
                    group.SameParty(current) && group.Leader==current.Leader;
            }
            if(!Allowed()){Halt(voucherNote="角色、队伍或收集设置已变，已停刷");return true;}
            reviewGrant=Allowed;voucherCount=me.Missing;voucherPrice=price;
            approvedStock=v;approvedReward=reward;
            voucher=RedeemBatch.ForDeparture(original,target,keep,saved,Allowed);
            voucher.SessionStartedUtc=v.SessionStartedUtc;
            redeemStarting=true;redeemArrived=false;redemptionDeadline=Now+85_000;
            Go(Stage.Inspect,"雕像够用，正在独立核对剩余装备和每笔价格",90_000);
            return true;
        }
        private static string StoppedReceipt(RedeemBatch bill)
        {
            string cause=bill.Error.Length>0?bill.Error:bill.Status;
            return $"已核对 {bill.ConfirmedCount}/{bill.ExpectedCount} 件、{bill.Spent} 枚 · "+
                (bill.Pending?"回执待核，未重发":"已停止后续兑换")+
                (cause.Length>0?" · "+cause:"");
        }
        private void AdvanceVouchers()
        {
            var bill=voucher!;
            if(Now>redemptionDeadline && step!=Stage.Halt)Halt("兑换核对超时，不再提交新订单");
            if(step==Stage.Halt || cancelled)bill.Cancel();
            if(departureScan is {} check)
            {
                AdvanceDeparture(check,bill);
                return;
            }
            if(bill.Running)bill.Tick();
            if(bill.ConfirmedCount!=previousPaid)
            {
                previousPaid=bill.ConfirmedCount;
                Log($"实收装备 {previousPaid}/{bill.ExpectedCount} · 已核对雕像支出 {bill.Spent}",true);
            }
            if(step==Stage.Halt || cancelled)
            {
                if(!bill.Running && (bill.Pending || bill.ConfirmedCount>0))
                {
                    voucherNote=StoppedReceipt(bill);
                    Log(voucherNote,true);
                }
                else if(bill.Running && bill.Pending)voucherNote="已停止提交，正在核对回执";
                return;
            }
            if(bill.Running){Message=bill.Status;return;}
            if(redeemStarting)
            {
                redeemStarting=false;
                var grant=reviewGrant;
                reviewGrant=null;
                if(approvedStock is {} stock && MatchesBill(stock,bill) && grant!=null && grant())
                {
                    redemptionGrant=grant;
                    me.Flags|=RedemptionVote.Offer;
                    voucherNote=$"核准 {bill.ExpectedCount} 件，需 {bill.TotalCost} 枚雕像，等全队达到目标";
                    Log(voucherNote+" · "+bill.Items,true);
                }
                else
                {
                    voucherNote="已停刷 · "+(bill.Error.Length>0?bill.Error:"两次核对的装备或价格不一致");
                    Log(voucherNote,true);voucher=null;Halt(voucherNote);return;
                }
                Go(Stage.Ready,voucherNote,600_000);return;
            }
            if(!redeemArrived)return;
            redeemArrived=false;redeemThisRun=false;
            if(!bill.Succeeded || bill.Pending || !bill.Closed || bill.ConfirmedCount!=voucherCount ||
                bill.Spent!=voucherPrice)
            {
                voucherNote=StoppedReceipt(bill);
                Halt(voucherNote);return;
            }
            voucherNote=$"已换齐 {bill.ConfirmedCount} 件，实扣 {bill.Spent} 枚雕像，商店已关闭";
            Log(voucherNote,true);
            openOnly=false;afterRun=false;
            BeginScan();
        }
        // Read-only and local. A vote never raises the fare limit or substitutes
        // for the trip's two live quote checks or the merchant's inventory audit.
        private bool CheckDeparture(out string issue)
        {
            issue="本人兑换授权待核";
            if(voucher is not {PreviewReady:true} bill || bill.ExpectedCount!=voucherCount ||
                bill.TotalCost!=voucherPrice || redemptionGrant==null || !redemptionGrant())return false;
            issue="本人角色或库存发生变化";
            if(!InventoryPort.Ready(actor) || DalamudServices.ClientState.TerritoryType!=179 ||
                approvedStock is not {} stock || !MatchesBill(stock,bill))return false;
            issue="本人导航正忙或不可用";
            if(!new Game().CanWalk)return false;
            issue="本人传送报价待核";
            IdolFare.Quote quote;
            try { if(!CrystariumQuote.Inspect(actor,false,out quote))return false; }
            catch(Exception ex) { Log("传送报价异常 · "+ex.GetType().Name,true);return false; }
            if(!IdolFare.Permit(quote,false,uint.MaxValue,out string detail))
            {
                if(quote.Price>quote.Bag.Gil)issue=$"本人传送费不足，需 {quote.Price} 金币";
                else if(quote.Price>0 && quote.Bag.Tickets>0)issue="本人传送券设置待核";
                Log(detail,true);
                return false;
            }
            approvedFare=quote.Price;
            issue="";
            return true;
        }
        private bool SettleVouchers(Team t,long now)
        {
            var result=RedemptionVote.Decide(bound,t.Rows,me,now);
            if(result==RedemptionVote.Result.Farm)return false;
            readyAt=0;
            if(result==RedemptionVote.Result.Pending)
            {
                voucherNote=RedemptionVote.NeedsCheck(me)?"本人目标待核，未兑换":"队友目标待核，未兑换";
                Halt(voucherNote);return true;
            }
            if(result==RedemptionVote.Result.Echo)
            {
                if(me.Has(RedemptionVote.Offer) && !me.Has(Signal.Helper) && !CheckDeparture(out string issue))
                {Halt(voucherNote=issue+"，未出发");return true;}
                redemptionEpochs=t.Rows.Select(x=>x.Generation).ToArray();
                me.Flags|=RedemptionVote.Acknowledge;
                Message="本人已确认，等待队友";
                Publish(now);return true;
            }
            if(t.Rows.Any(x=>x.Step==Stage.Halt || x.Has(Signal.LastRun)) ||
                !t.Rows.Select(x=>x.Generation).SequenceEqual(redemptionEpochs))
            {Halt(voucherNote="队伍已变更或队友已停止，未兑换");return true;}
            if(result!=RedemptionVote.Result.End)return true;
            if(me.Has(Signal.Helper) || !me.Has(RedemptionVote.Offer))
            {Finish(me.Has(Signal.Helper)?"队友准备兑换，结束打工":"本人目标已核实，无需兑换");Publish(now);return true;}
            return DepartAfterReview(now,t);
        }

        // An offer may have waited for teammates. Keep Ready and the existing
        // acknowledgement visible while one asynchronous Omni scan runs.
        private bool DepartAfterReview(long now,Team? peers=null)
        {
            if(departureScan!=null || trip!=null || redeemArrived || ReceiptInFlight)return true;
            if(approvedFare==null || voucher is not {} bill || approvedStock is not {} stock ||
                approvedReward==null || !MatchesBill(stock,bill) ||
                redemptionGrant==null || !redemptionGrant() || !InventoryPort.Ready(actor) ||
                DalamudServices.ClientState.TerritoryType!=179)
            {Halt(voucherNote="本人授权或库存发生变化，未出发");return true;}
            departureJobs=ReadPartyJobs(bound);
            if(departureJobs.Length!=bound.Count)
            {Halt(voucherNote="未能核对队员职业，未出发");return true;}
            departureTeam=peers;
            departureScan=new InventoryProbe();
            redeemStarting=true;
            redemptionDeadline=now+65_000;
            Message="出发前正在复核 Omni 库存";
            departureScan.Begin(actor);
            return true;
        }

        private void AdvanceDeparture(InventoryProbe probe,RedeemBatch bill)
        {
            var check=redemptionGrant;
            if(approvedFare is not uint limit || approvedStock is not {} prior || approvedReward is not {} goal ||
                !armed || mode!=Mode.Farm || step!=Stage.Ready || !me.Has(RedemptionVote.Offer) ||
                me.Missing!=voucherCount || RedemptionVote.NeedsCheck(me) ||
                check==null || !check() || DalamudServices.ClientState.TerritoryType!=179 ||
                !ReferenceEquals(voucher,bill))
            {Halt(voucherNote="本人授权或库存发生变化，未出发");return;}
            probe.Tick();
            if(!ReferenceEquals(departureScan,probe) || probe.Running)return;
            if(probe.Result is not {} fresh || ReferenceEquals(fresh,prior))
            {Halt(voucherNote="未能重新读取 Omni 库存，未出发");return;}
            fresh.SessionStartedUtc=prior.SessionStartedUtc;
            fresh.TargetJobsMask=prior.TargetJobsMask;
            if(fresh.Character!=actor || fresh.Host!=prior.Host || fresh.Revision<prior.Revision ||
                fresh.Job!=prior.Job || fresh.Set!=prior.Set || !CanPreviewInsteadOfQueue(fresh,voucherCount) ||
                !CanReview(fresh,goal,voucherCount) || !MatchesBill(fresh,bill) ||
                !check() || !InventoryPort.Ready(actor) || !ReferenceEquals(departureScan,probe))
            {Halt(voucherNote="装备、雕像或背包空位发生变化，未出发");return;}
            if(departureTeam is {} group &&
               (!group.Rows.Select(x=>x.Generation).SequenceEqual(redemptionEpochs) ||
                RedemptionVote.Decide(bound,group.Rows,me,Now)!=RedemptionVote.Result.End))
            {Halt(voucherNote="队伍确认发生变化，未出发");return;}
            var peers=departureTeam;
            var jobs=departureJobs;
            bool StillApproved()=>ReferenceEquals(voucher,bill) && ReferenceEquals(check,redemptionGrant) &&
                check() && PartyJobsMatch(bound,jobs) && bill.ReadyToDepart(fresh);
            bool VerifyFare()
            {
                if(!StillApproved())return false;
                // Re-read the original party channel on the dispatching frame.
                // Channel witnesses can veto, never grant a local trip.
                if(peers==null)return VerifyChannelFare();
                long at=Now;
                return peers.Publish(me,at) && peers.Complete &&
                    peers.Rows.Select(x=>x.Generation).SequenceEqual(redemptionEpochs) &&
                    peers.Rows.All(x=>at-x.Stamp<=1200 && x.Round==me.Round && x.Sequence==me.Sequence &&
                        x.LastSettled==me.LastSettled && !x.Has(Signal.LastRun) && x.Has(RedemptionVote.Acknowledge) &&
                        (x.Mode==Mode.Farm && x.Step==Stage.Ready ||
                         x.Mode==Mode.Off && x.Step is Stage.Inspect or Stage.Finish));
            }
            departureScan=null;departureTeam=null;redeemStarting=false;
            approvedStock=null;approvedReward=null;
            long now=Now;
            if(peers==null)
            {
                if(!redeemThisRun || !BindChannelFare(now,StillApproved))
                {Halt("本人或小队兑换确认已失效，未出发");return;}
            }
            else
            {
                Finish("全队已确认，准备前往水晶都");
                Publish(now);
            }
            if(!StartIdolTravel(false,limit,check,VerifyFare,()=>
            {
                if(!check() || !ReferenceEquals(voucher,bill) || !InventoryPort.Ready(actor) ||
                    !bill.BeginArrival(execute:true))
                {Halt("抵达后未核实本批授权或商人位置");return;}
                redeemArrived=true;previousPaid=0;
                redemptionDeadline=Now+1_500_000;
                Go(Stage.Inspect,"已抵达，复核本机缺件与每笔价格",1_510_000);
            }))Halt("前往水晶都的行程未能开始，未发起兑换");
        }
    }
#endif

#endif

#if !BOZJA_CHECKS
    // Each load starts quiet. A diagnostic session never opts a player into chat.
    private static class DebugOutput
    {
        internal static volatile bool Enabled, Chat;
        internal static void Set(bool enable)
        {
            if(!enable) Chat=false;
            Enabled=enable;
        }
        internal static void Info(string text){if(Enabled)DalamudServices.PluginLog.Information(text);}
        internal static void Warn(string text){if(Enabled)DalamudServices.PluginLog.Warning(text);}
        internal static void Warn(Exception ex,string text){if(Enabled)DalamudServices.PluginLog.Warning(ex,text);}
        internal static void Print(string text){if(Enabled && Chat)DalamudServices.ChatGUI.Print(text);}
    }

#endif
}
