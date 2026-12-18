using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Aurora;
using AuroraPatch;
using HarmonyLib;

namespace UntidalLock
{
    public class UntidalLock : AuroraPatch.Patch
    {
        public override string Description =>
            "Adds a \"Remove Tidal Lock\" fleet order (queueable, like Stabilise Lagrange Point) for tidally locked bodies using Tractor ships and fuel. A tractor fleet sitting in orbit with enough fuel can also do it automatically.";

        public override IEnumerable<string> Dependencies => new List<string>();

        protected override void Loaded(Harmony harmony)
        {
            UntidalLockLogic.Owner = this;
            UntidalLockLogic.Initialize();

            // Hook per-population increment pass (i7.ew(decimal))
            MethodInfo egTarget = AccessTools.Method(typeof(global::i7), "ew", new[] { typeof(decimal) });
            if (egTarget == null)
            {
                throw new Exception("[UntidalLock] Could not bind i7.ew(decimal).");
            }

            HarmonyMethod egPostfix = new HarmonyMethod(
                AccessTools.Method(typeof(UntidalLockLogic), nameof(UntidalLockLogic.PopIncrementPostfix)));
            harmony.Patch(egTarget, null, egPostfix, null, null);

            // Hook body classification pass lr.e(bool) to prevent vanilla re-locking when UI opens
            MethodInfo eTarget = AccessTools.Method(typeof(global::lr), "e", new[] { typeof(bool) });
            if (eTarget != null)
            {
                HarmonyMethod ePostfix = new HarmonyMethod(
                    AccessTools.Method(typeof(UntidalLockLogic), nameof(UntidalLockLogic.BodyRecalcPostfix)));
                harmony.Patch(eTarget, null, ePostfix, null, null);
            }

            // ---- Fleet-order support (queueable "Remove Tidal Lock" order) ----
            // All three hooks are required together: registering the action without being able to
            // finish it would leave orders stuck in a fleet's queue, so it is all-or-nothing.
            MethodInfo kqTarget = AccessTools.Method(typeof(global::a3), "k3", new Type[0]);
            MethodInfo listTarget = AccessTools.Method(typeof(global::gj), "w",
                new[] { typeof(global::h7), typeof(System.Windows.Forms.ListView) });
            MethodInfo a6Target = AccessTools.Method(typeof(global::a3), "a7", new[] { typeof(decimal) });
            // gj.b6(decimal): the fleet time-step Aurora calls on EVERY pass of its per-order loop inside a7.
            // This is where the order must be completed -- see FleetTimeStepPostfix for why.
            MethodInfo stepTarget = AccessTools.Method(typeof(global::gj), "b6", new[] { typeof(decimal) });

            if (kqTarget != null && listTarget != null && a6Target != null && stepTarget != null && UntidalLockLogic.OrderPrerequisitesOk)
            {
                harmony.Patch(kqTarget, null, new HarmonyMethod(
                    AccessTools.Method(typeof(UntidalLockLogic), nameof(UntidalLockLogic.RegisterActionPostfix))), null, null);
                harmony.Patch(listTarget, null, new HarmonyMethod(
                    AccessTools.Method(typeof(UntidalLockLogic), nameof(UntidalLockLogic.AvailableOrdersPostfix))), null, null);
                harmony.Patch(a6Target,
                    new HarmonyMethod(AccessTools.Method(typeof(UntidalLockLogic), nameof(UntidalLockLogic.FleetOrdersPrefix))),
                    new HarmonyMethod(AccessTools.Method(typeof(UntidalLockLogic), nameof(UntidalLockLogic.FleetOrdersPostfix))),
                    null,
                    new HarmonyMethod(AccessTools.Method(typeof(UntidalLockLogic), nameof(UntidalLockLogic.FleetOrdersFinalizer))));
                harmony.Patch(stepTarget, null, new HarmonyMethod(
                    AccessTools.Method(typeof(UntidalLockLogic), nameof(UntidalLockLogic.FleetTimeStepPostfix))), null, null);
                UntidalLockLogic.OrderSupportActive = true;
            }
            else
            {
                LogError(string.Format(
                    "[UntidalLock] Fleet order NOT enabled (a3.k3={0}, gj.w(h7,ListView)={1}, a3.a7(decimal)={2}, gj.b6(decimal)={4}, prerequisites={3}). " +
                    "Aurora.exe probably changed; the passive orbit unlock might still works.",
                    kqTarget != null, listTarget != null, a6Target != null, UntidalLockLogic.OrderPrerequisitesOk, stepTarget != null));
            }

            LogInfo(string.Format(
                "[UntidalLock] Fleet order \"{0}\" (action {1}): {2}",
                UntidalLockLogic.UnlockActionName, UntidalLockLogic.UnlockActionId,
                UntidalLockLogic.OrderSupportActive ? "Enabled" : "DISABLED"));

            LogInfo(string.Format(
                "[UntidalLock] Active. Req Fuel: {0:N0}L | Displayed Day: {1}h | DB Persist: {2}",
                UntidalLockLogic.RequiredFuel,
                UntidalLockLogic.DisplayedDayLength,
                UntidalLockLogic.DbPersistenceAvailable ? "Enabled" : "DISABLED (see log above)"));
        }
    }

    public static class UntidalLockLogic
    {
        // ------------------------------------------------------------------ Tuning Knobs

        /// <summary>Total litres of fuel consumed from orbiting fleet ships.</summary>
        public static decimal RequiredFuel = 2500000m;

        /// <summary>Cosmetic value written to lr.a7 (DayValue display in UI).</summary>
        public static double DisplayedDayLength = 24.0;

        /// <summary>
        /// If true (original behaviour) a tractor fleet that is simply sitting in orbit of a locked,
        /// colonised body with enough fuel unlocks it automatically at the next population increment.
        /// Set to false if you only want the explicit, queueable fleet order.
        /// </summary>
        public static bool PassiveUnlockEnabled = false;

        // ------------------------------------------------------------------ Fleet order identity
        //
        // Found by reading Aurora.exe: DIM_MoveAction rows are loaded into a3.b7 (Dictionary<fv, h6>)
        // by a3.k3(). The order list a fleet is offered is built by gj.w(h7, ListView); the orders are
        // processed each increment by a3.a7(decimal), which ignores action IDs it does not know and
        // only drops an order once its "finished" flag (ic.z) is set. This mod therefore:
        //   1. adds its own h6 (action) to a3.b7 after every k3(),
        //   2. appends it to the offered-orders list for locked bodies,
        //   3. after each a7(), completes the order itself when the fleet is in orbit of the body.
        // 5000 is far outside Aurora's own range (the 3.3.1 table ends at 237) so it can never collide with a future action.
        public const int UnlockActionId = 5000;
        public const int UnlockActionDisplayOrder = 6160; // Stabilise Lagrange Point is 6150
        public const string UnlockActionName = "Remove Tidal Lock";

        // DIM_EventType ids (verified in AuroraDB.db) and Aurora's destination-type codes.
        // Success message uses 133 "Civilian Construction": it appears in the event log but does NOT interrupt
        // (pause) the game. 45 "Orders Completed" has PlayerInterrupt = 1 and would stop the clock every time.
        private const int EventSuccess = 133;
        private const int EventOrdersNotPossible = 42;
        private const int EventInsufficientFuel = 46;
        private const int DestTypeSystemBody = 2;
        private const int DestTypePopulation = 15; // ic.l is still the BODY id for population destinations

        internal static bool OrderSupportActive;
        internal static bool InOrderPass;          // true only while a3.a7 (the fleet order pass) is running

        // Safety net: if our order is somehow still unfinished after this many loop passes inside ONE
        // a7 call, it is force-finished so the game can never hang on it.
        private const int MaxSpinIterations = 1000;
        private static global::ic _spinOrder;
        private static int _spinCount;
        internal static bool OrderPrerequisitesOk;

        internal static AuroraPatch.Patch Owner;

        // ------------------------------------------------------------------ Direct DB persistence
        //
        // Aurora's own save path either isn't reliably invoked for these bodies during an
        // increment, or skips rows our reflection writes don't mark as changed -- unconfirmed
        // either way without Aurora.exe. Rather than guess, this writes straight to
        // AuroraDB.db itself, independent of whatever Aurora's native save does.
        //
        // Verified against the real DB schema:
        //   FCT_SystemBody.TidalLock / DayValue, keyed by SystemBodyID (INTEGER PRIMARY KEY)
        //   FCT_Ship.Fuel,                       keyed by ShipID       (= a5.bg)
        //
        // Verified in Aurora 3.3.1 by reading the body save routine (a3.jl): "@SystemBodyID" is
        // bound from lr.aa (Int32), "@TidalLock" from lr.bx and "@DayValue" from lr.a7.
        // Note lr.aa is the row's own SystemBodyID, not a size or a period.
        private const string SystemBodyIdFieldName = "aa";

        private static string _dbPath;
        internal static bool DbPersistenceAvailable { get; private set; }

        // ------------------------------------------------------------------ Internal Reflection & Trackers

        private static FieldInfo _gameRootField;
        private static MethodInfo _recalcBody;
        private static Func<global::gj, AuroraComponentType, object> _fleetHasComponent;
        private static bool _loggedError;
        private static FieldInfo _fleetGameField;      // gj.w (private) -> owning a3
        private static MethodInfo _fleetNameGetter;    // gj.get_FleetName
        private static Func<global::gg, double> _toDouble;  // gg.a(gg): fleet X/Y position -> double

        /// <summary>Tracks system body references unlocked by this mod so lr.e(bool) doesn't re-lock them.</summary>
        private static readonly HashSet<global::lr> UnlockedBodies = new HashSet<global::lr>();

        private static double ToDouble(global::gg value)
        {
            return _toDouble != null ? _toDouble(value) : 0.0;
        }

        internal static void Initialize()
        {
            MethodInfo toDouble = typeof(global::gg).GetMethod("a", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic,
                null, new[] { typeof(global::gg) }, null);
            if (toDouble != null && toDouble.ReturnType == typeof(double))
                _toDouble = (Func<global::gg, double>)Delegate.CreateDelegate(typeof(Func<global::gg, double>), toDouble);
            // Access private field i7.k (type a3) -> global game state root
            _gameRootField = AccessTools.Field(typeof(global::i7), "k");

            // lr.cy() -> downstream classification and atmosphere recalculation
            _recalcBody = AccessTools.Method(typeof(global::lr), "cy", new Type[0]);

            // Bind gj.w(AuroraComponentType) helper to check tractor beams
            MethodInfo compHelper = AccessTools.Method(typeof(global::gj), "w", new[] { typeof(AuroraComponentType) });
            if (compHelper != null)
            {
                _fleetHasComponent = (Func<global::gj, AuroraComponentType, object>)Delegate.CreateDelegate(
                    typeof(Func<global::gj, AuroraComponentType, object>), compHelper);
            }

            // Locate AuroraDB.db next to Aurora.exe (same folder AuroraRoot points the build at)
            string candidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AuroraDB.db");
            if (File.Exists(candidate))
            {
                _dbPath = candidate;
            }
            else
            {
                LogOnce("[UntidalLock] AuroraDB.db not found at " + candidate +
                        ". Direct DB persistence disabled; unlock will still apply in-memory but won't survive a reload.");
            }

            // Confirm the SystemBodyID field before ever attempting a write, so a bad guess
            // fails loudly once at startup instead of silently no-oping every increment.
            if (_dbPath != null)
            {
                FieldInfo idField = AccessTools.Field(typeof(global::lr), SystemBodyIdFieldName);
                if (idField == null || (idField.FieldType != typeof(int) && idField.FieldType != typeof(long)))
                {
                    LogOnce("[UntidalLock] lr." + SystemBodyIdFieldName +
                            " does not resolve to an int/long field -- SystemBodyID is still unverified. " +
                            "Direct DB persistence disabled until this is fixed in source. See comment above SystemBodyIdFieldName.");
                    _dbPath = null;
                }
            }

            DbPersistenceAvailable = _dbPath != null;

            // Fleet-order prerequisites (private gj.w field = owning game; FleetName getter).
            _fleetGameField = AccessTools.Field(typeof(global::gj), "w");
            _fleetNameGetter = AccessTools.Method(typeof(global::gj), "get_FleetName");
            OrderPrerequisitesOk = _fleetGameField != null && _fleetGameField.FieldType == typeof(global::a3);
            if (!OrderPrerequisitesOk)
            {
                LogOnce("[UntidalLock] gj.w is not the expected a3 field; fleet order disabled.");
            }
        }

        // ------------------------------------------------------------------ Postfix Hooks

        public static void PopIncrementPostfix(global::i7 __instance)
        {
            try
            {
                if (!PassiveUnlockEnabled) return;

                global::i7 pop = __instance;
                if (pop == null) return;

                global::lr body = pop.aa;
                if (body == null) return;

                // Safely evaluate TidalLock flag
                if (!IsBodyTidallyLocked(body)) return;

                // Access global game object via reflection
                if (_gameRootField == null) return;
                global::a3 game = _gameRootField.GetValue(pop) as global::a3;
                if (game == null || game.bo == null) return;

                // Find a qualifying fleet in orbit of this body
                global::gj qualifyingFleet = null;
                foreach (global::gj fleet in game.bo.Values)
                {
                    if (fleet == null || fleet.k != body) continue;
                    if (fleet.h != pop.l) continue; // Must belong to same race

                    // Check for Tractor Beam
                    if (_fleetHasComponent != null && _fleetHasComponent(fleet, AuroraComponentType.TractorBeam) == null)
                        continue;

                    // Calculate fleet fuel total (a5.cc = Fuel)
                    decimal fleetFuel = 0m;
                    if (fleet.g != null)
                    {
                        foreach (global::a5 ship in fleet.g)
                        {
                            if (ship != null) fleetFuel += ship.cc;
                        }
                    }

                    if (fleetFuel >= RequiredFuel)
                    {
                        qualifyingFleet = fleet;
                        break;
                    }
                }

                if (qualifyingFleet == null) return;

                // ---- Conditions Met: Execute Unlock ----
                ApplyUnlock(body, qualifyingFleet);
            }
            catch (Exception e)
            {
                LogOnce("[UntidalLock] PopIncrementPostfix error: " + e);
            }
        }

        public static void BodyRecalcPostfix(global::lr __instance)
        {
            // Forces TidalLock to stay false if UI calls lr.e(bool) again
            if (__instance != null && UnlockedBodies.Contains(__instance))
            {
                SetTidalLockState(__instance, false);
            }
        }

        // ------------------------------------------------------------------ Shared unlock routine

        /// <summary>
        /// Performs the actual unlock. Used by both the queued fleet order and the passive orbit trigger,
        /// so the two paths can never drift apart.
        /// </summary>
        private static void ApplyUnlock(global::lr body, global::gj fleet)
        {
            DeductFleetFuel(fleet, RequiredFuel);

            // 1. Unlock body & update cosmetic day value safely via reflection
            SetTidalLockState(body, false);
            SetDoubleField(body, "a7", DisplayedDayLength); // Cosmetic DayValue = 24.0h
            UnlockedBodies.Add(body);

            // 2. Trigger Aurora's internal reclassification. Colony cost and population limits are
            //    worked out from the TidalLock flag whenever they are needed, so nothing else needs setting.
            if (_recalcBody != null)
            {
                try { _recalcBody.Invoke(body, null); }
                catch (Exception e) { LogOnce("[UntidalLock] lr.cy() failed: " + e.Message); }
            }

            // 3. Write the persisted fields straight to AuroraDB.db, independent of
            //    whatever Aurora's own save path does or doesn't pick up.
            PersistUnlockToDatabase(body, fleet);

            if (Owner != null)
            {
                Owner.LogInfo(string.Format(
                    "[UntidalLock] Body unlocked! Day: {0}h | Drained {1:N0}L fuel. | DB write: {2}",
                    DisplayedDayLength, RequiredFuel,
                    DbPersistenceAvailable ? "attempted" : "skipped (disabled)"));
            }
        }

        private static decimal GetFleetFuel(global::gj fleet)
        {
            decimal total = 0m;
            if (fleet != null && fleet.g != null)
            {
                foreach (global::a5 ship in fleet.g)
                {
                    if (ship != null) total += ship.cc;
                }
            }
            return total;
        }

        /// <summary>
        /// True if any ship in the fleet carries a tractor beam. Checks both Aurora's own capability
        /// list (fw 31 -- the list its built-in tractor orders use) and the component lookup the
        /// passive path already relied on.
        /// </summary>
        private static bool FleetHasTractor(global::gj fleet)
        {
            try
            {
                if (fleet.f != null && fleet.f.Contains((global::fw)31)) return true;
            }
            catch { }

            try
            {
                if (_fleetHasComponent != null && _fleetHasComponent(fleet, AuroraComponentType.TractorBeam) != null) return true;
            }
            catch { }

            return false;
        }

        // ------------------------------------------------------------------ Fleet order: registration

        /// <summary>
        /// Postfix on a3.k3() (loads DIM_MoveAction into a3.b7). Adds our action after every load.
        /// The game runs k3() before it loads FCT_MoveOrders, so saved "Remove Tidal Lock" orders
        /// always find their action when the game is loaded.
        /// </summary>
        public static void RegisterActionPostfix(global::a3 __instance)
        {
            try
            {
                if (__instance == null || __instance.b7 == null) return;

                global::fv key = (global::fv)UnlockActionId;
                if (__instance.b7.ContainsKey(key)) return;

                global::h6 action = new global::h6();
                action.a = (global::fw)0;   // MoveRequirementID: none -- availability is decided in AvailableOrdersPostfix
                action.b = key;             // MoveActionID
                action.c = (global::fx)0;   // DestinationItemType: none
                action.d = UnlockActionDisplayOrder;
                action.z = UnlockActionName; // Description (shown in the list and in the queued order text)
                // All boolean flags stay false on purpose. In particular SystemBody flag stays false so
                // Aurora's own list-builder never offers this on every planet; we add it ourselves below.

                __instance.b7.Add(key, action);
            }
            catch (Exception e)
            {
                LogOnce("[UntidalLock] RegisterActionPostfix error: " + e);
            }
        }

        // ------------------------------------------------------------------ Fleet order: UI list

        /// <summary>
        /// Postfix on gj.w(h7, ListView), the method that fills the fleet window's "available orders"
        /// list for the selected destination. Offers "Remove Tidal Lock" when the destination is a
        /// tidally locked body (or a colony on one) and the fleet has a tractor beam.
        /// </summary>
        public static void AvailableOrdersPostfix(global::gj __instance, global::h7 __0, System.Windows.Forms.ListView __1)
        {
            try
            {
                if (!OrderSupportActive || __instance == null || __0 == null || __1 == null) return;

                global::a3 game = GetGame(__instance);
                if (game == null || game.b7 == null) return;

                global::h6 action;
                if (!game.b7.TryGetValue((global::fv)UnlockActionId, out action) || action == null) return;

                global::lr body = ResolveBody(game, (int)__0.e, __0.f, __0.c);
                if (body == null || !IsBodyTidallyLocked(body)) return;
                if (!FleetHasTractor(__instance)) return;

                foreach (System.Windows.Forms.ListViewItem existing in __1.Items)
                {
                    if (object.ReferenceEquals(existing.Tag, action)) return; // already listed
                }

                System.Windows.Forms.ListViewItem item = new System.Windows.Forms.ListViewItem(action.z);
                item.Tag = action; // Aurora reads the ho back out of Tag when "Add Order" is pressed
                __1.Items.Add(item);
            }
            catch (Exception e)
            {
                LogOnce("[UntidalLock] AvailableOrdersPostfix error: " + e);
            }
        }

        // ------------------------------------------------------------------ Fleet order: execution

        /// <summary>Prefix on a3.a7(decimal): marks that we are inside Aurora's fleet-order pass.</summary>
        public static void FleetOrdersPrefix()
        {
            InOrderPass = true;
            _spinOrder = null;
            _spinCount = 0;
        }

        /// <summary>Finalizer on a3.a7(decimal): always clears the flag, even if Aurora throws.</summary>
        public static Exception FleetOrdersFinalizer(Exception __exception)
        {
            InOrderPass = false;
            return __exception; // pass any exception through untouched
        }

        /// <summary>
        /// Postfix on gj.b6(decimal) -- THE place the order is actually completed.
        ///
        /// Why not just do it after a7() returns? Inside a7, Aurora processes one order in a loop:
        /// "run the order; if time is left and the order is not finished, run the same order again".
        /// Orders it does not recognise do nothing and never finish, so once the fleet ARRIVES with
        /// time to spare, that loop spins forever and a7 never returns (the game freezes on the turn
        /// the unlock would happen). gj.b6(decimal) is called on every pass of that loop, right before
        /// the "is it finished?" test, so finishing the order here lets the loop exit normally.
        /// </summary>
        public static void FleetTimeStepPostfix(global::gj __instance)
        {
            if (!OrderSupportActive || !InOrderPass || __instance == null) return;

            global::ic current = null;
            try
            {
                current = GetCurrentOrder(__instance);
                if (current == null || current.h == null || (int)current.h.b != UnlockActionId) return;

                global::a3 game = GetGame(__instance);
                if (game == null)
                {
                    FinishOrder(__instance, current);
                    return;
                }

                if (object.ReferenceEquals(current, _spinOrder)) _spinCount++;
                else { _spinOrder = current; _spinCount = 1; }

                ProcessUnlockOrder(game, __instance, current);

                if (!current.z && _spinCount >= MaxSpinIterations)
                {
                    PostFleetEvent(game, __instance, EventOrdersNotPossible,
                        SafeFleetName(__instance) + " could not complete its Remove Tidal Lock order. Order cancelled.");
                    FinishOrder(__instance, current);
                }
            }
            catch (Exception e)
            {
                LogOnce("[UntidalLock] FleetTimeStepPostfix error: " + e);
                // Whatever went wrong, make sure this order can never keep the loop spinning.
                try { if (current != null && !current.z) FinishOrder(__instance, current); } catch { }
            }
        }

        /// <summary>
        /// Fallback after a7() returns (e.g. a fleet that was already in orbit and never entered the
        /// loop on this pass). Same rule: if the fleet's CURRENT order is ours and it is in orbit of
        /// the destination, finish it.
        /// </summary>
        public static void FleetOrdersPostfix(global::a3 __instance)
        {
            try
            {
                if (!OrderSupportActive || __instance == null || __instance.bo == null) return;

                // Snapshot: we only mutate fleet/body fields (never the collections), but stay safe.
                List<global::gj> fleets = new List<global::gj>(__instance.bo.Values);
                foreach (global::gj fleet in fleets)
                {
                    if (fleet == null || fleet.a == null || fleet.a.Count == 0 || fleet.ay) continue;

                    global::ic current = GetCurrentOrder(fleet);
                    if (current == null || current.h == null) continue;
                    if ((int)current.h.b != UnlockActionId) continue;

                    ProcessUnlockOrder(__instance, fleet, current);
                }
            }
            catch (Exception e)
            {
                LogOnce("[UntidalLock] FleetOrdersPostfix error: " + e);
            }
        }

        /// <summary>Current order = lowest-numbered order that is not already finished.</summary>
        private static global::ic GetCurrentOrder(global::gj fleet)
        {
            if (fleet == null || fleet.a == null) return null;

            global::ic current = null;
            foreach (global::ic order in fleet.a.Values)
            {
                if (order == null || order.z) continue;
                if (current == null || order.k < current.k) current = order;
            }
            return current;
        }

        /// <summary>
        /// Marks an order finished the same way Aurora does at the end of its order loop: set the
        /// finished flag, record it in the fleet history (gj.b6(string)), and re-queue it if the fleet
        /// has "cycle orders" ticked (gj.v == Checked -> gj.w(order)).
        /// </summary>
        private static void FinishOrder(global::gj fleet, global::ic order)
        {
            if (order == null || order.z) return;
            order.z = true;

            try { fleet.b6(order.v); }
            catch (Exception e) { LogOnce("[UntidalLock] Could not write fleet history entry: " + e.Message); }

            try
            {
                if (fleet.v == System.Windows.Forms.CheckState.Checked) fleet.w(order);
            }
            catch (Exception e) { LogOnce("[UntidalLock] Could not re-queue cycled order: " + e.Message); }
        }

        private static void ProcessUnlockOrder(global::a3 game, global::gj fleet, global::ic order)
        {
            string fleetName = SafeFleetName(fleet);

            global::lr body = ResolveBody(game, (int)order.f, order.l, order.g);
            if (body == null)
            {
                FinishOrder(fleet, order);
                PostFleetEvent(game, fleet, EventOrdersNotPossible,
                    fleetName + " cannot remove a tidal lock: the destination body could not be found. Order cancelled.");
                return;
            }

            // Not there yet (Aurora is still moving it) -- leave the order queued.
            if (!object.ReferenceEquals(fleet.k, body)) return;

            string bodyName = BodyDisplayName(body, fleet.h);

            if (!IsBodyTidallyLocked(body))
            {
                FinishOrder(fleet, order);
                PostFleetEvent(game, fleet, EventOrdersNotPossible,
                    fleetName + " cannot remove the tidal lock of " + bodyName + " as it is not tidally locked. Order cancelled.");
                return;
            }

            if (!FleetHasTractor(fleet))
            {
                FinishOrder(fleet, order);
                PostFleetEvent(game, fleet, EventOrdersNotPossible,
                    fleetName + " cannot remove the tidal lock of " + bodyName + " as it has no ship with a tractor beam. Order cancelled.");
                return;
            }

            decimal fuel = GetFleetFuel(fleet);
            if (fuel < RequiredFuel)
            {
                FinishOrder(fleet, order);
                PostFleetEvent(game, fleet, EventInsufficientFuel, string.Format(
                    "{0} cannot remove the tidal lock of {1}: it has {2:N0} L of fuel but {3:N0} L is required. Order cancelled.",
                    fleetName, bodyName, fuel, RequiredFuel));
                return;
            }

            ApplyUnlock(body, fleet);
            FinishOrder(fleet, order); // Aurora removes finished orders at the end of its pass
            PostFleetEvent(game, fleet, EventSuccess, string.Format(
                "{0} has removed the tidal lock of {1} using {2:N0} L of fuel. Day length is now {3}h.",
                fleetName, bodyName, RequiredFuel, DisplayedDayLength));
        }

        // ------------------------------------------------------------------ Fleet order helpers

        private static global::a3 GetGame(global::gj fleet)
        {
            if (_fleetGameField == null || fleet == null) return null;
            return _fleetGameField.GetValue(fleet) as global::a3;
        }

        /// <summary>
        /// Resolves the body for a destination. For a system-body destination the id is the body id;
        /// for a population destination Aurora also stores the body id (it indexes a3.by with it),
        /// but the population's own body is preferred when we have it.
        /// </summary>
        private static global::lr ResolveBody(global::a3 game, int destType, int destId, global::i7 pop)
        {
            if (destType == DestTypePopulation && pop != null && pop.aa != null) return pop.aa;

            if ((destType == DestTypeSystemBody || destType == DestTypePopulation) && game != null && game.by != null)
            {
                global::lr body;
                if (game.by.TryGetValue(destId, out body)) return body;
            }
            return null;
        }

        /// <summary>
        /// The body's name as the given race sees it. lr.cq(aj) is Aurora's own routine for that: the race's
        /// custom name if it has one, otherwise the generated default ("System-A III" etc.). lr.b0 alone is
        /// only the custom-name column, which is empty for default-named bodies.
        /// </summary>
        private static string BodyDisplayName(global::lr body, global::aj race)
        {
            try
            {
                if (race != null)
                {
                    string shown = body.cq(race);
                    if (!string.IsNullOrEmpty(shown) && shown != "error") return shown;
                }
                if (!string.IsNullOrEmpty(body.b0)) return body.b0;
            }
            catch { }
            return "the body";
        }

        private static string SafeFleetName(global::gj fleet)
        {
            try
            {
                if (_fleetNameGetter != null)
                {
                    object name = _fleetNameGetter.Invoke(fleet, null);
                    if (name != null) return name.ToString();
                }
            }
            catch { }
            return "Fleet";
        }

        private static void PostFleetEvent(global::a3 game, global::gj fleet, int eventType, string text)
        {
            try
            {
                if (game == null || game.bl == null || fleet == null) return;

                // Same call Aurora uses for its own fleet messages (category 10 = Fleet).
                game.bl.b((global::fy)eventType, text, fleet.h,
                    fleet.i != null ? fleet.i.h : null, ToDouble(fleet.av), ToDouble(fleet.aw), AuroraEventCategory.Fleet);
            }
            catch (Exception e)
            {
                LogOnce("[UntidalLock] Could not post event log message: " + e.Message);
            }
        }

        // ------------------------------------------------------------------ Direct DB Write

        /// <summary>
        /// Writes the unlock directly to AuroraDB.db (FCT_SystemBody.TidalLock/DayValue and
        /// FCT_Ship.Fuel for every ship in the qualifying fleet), bypassing Aurora's own save
        /// pipeline entirely. No-ops (with a one-time log) if SystemBodyIdFieldName above
        /// hasn't been filled in with a verified field name, or if AuroraDB.db couldn't be
        /// located.
        /// </summary>
        private static void PersistUnlockToDatabase(global::lr body, global::gj fleet)
        {
            if (!DbPersistenceAvailable) return;

            int? systemBodyId = GetIntField(body, SystemBodyIdFieldName);
            if (systemBodyId == null)
            {
                LogOnce("[UntidalLock] Could not read lr." + SystemBodyIdFieldName + " on this body instance; DB write skipped.");
                return;
            }

            // Unconditional (not gated by the single-shot LogOnce) so a failed write is
            // never silently swallowed behind some earlier, unrelated logged error.
            if (Owner != null)
            {
                Owner.LogInfo("[UntidalLock] Persisting unlock: DB=" + _dbPath +
                               " SystemBodyID=" + systemBodyId.Value);
            }

            try
            {
                using (var conn = new System.Data.SQLite.SQLiteConnection("Data Source=" + _dbPath + ";Version=3;"))
                {
                    conn.Open();

                    using (var pragma = conn.CreateCommand())
                    {
                        // Wait up to 5s for Aurora's own connection to release its lock
                        // instead of throwing SQLITE_BUSY immediately.
                        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
                        pragma.ExecuteNonQuery();
                    }

                    using (var tx = conn.BeginTransaction())
                    {
                        int bodyRowsAffected;
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandText = "UPDATE FCT_SystemBody SET TidalLock = 0, DayValue = @day WHERE SystemBodyID = @id;";
                            cmd.Parameters.AddWithValue("@day", DisplayedDayLength);
                            cmd.Parameters.AddWithValue("@id", systemBodyId.Value);
                            bodyRowsAffected = cmd.ExecuteNonQuery();
                        }

                        int shipRowsAffected = 0;
                        int shipRowsAttempted = 0;
                        if (fleet != null && fleet.g != null)
                        {
                            foreach (global::a5 ship in fleet.g)
                            {
                                if (ship == null) continue;
                                int? shipId = GetIntField(ship, "bg"); // a5.bg = ShipID
                                if (shipId == null) continue;
                                shipRowsAttempted++;

                                using (var cmd = conn.CreateCommand())
                                {
                                    cmd.CommandText = "UPDATE FCT_Ship SET Fuel = @fuel WHERE ShipID = @id;";
                                    cmd.Parameters.AddWithValue("@fuel", (double)ship.cc);
                                    cmd.Parameters.AddWithValue("@id", shipId.Value);
                                    shipRowsAffected += cmd.ExecuteNonQuery();
                                }
                            }
                        }

                        tx.Commit();

                        if (Owner != null)
                        {
                            Owner.LogInfo(string.Format(
                                "[UntidalLock] DB write result: FCT_SystemBody rows updated={0} (expected 1) | FCT_Ship rows updated={1}/{2}",
                                bodyRowsAffected, shipRowsAffected, shipRowsAttempted));
                            if (bodyRowsAffected == 0)
                            {
                                Owner.LogError("[UntidalLock] WARNING: 0 rows matched SystemBodyID=" + systemBodyId.Value +
                                    " in FCT_SystemBody. The field/ID is wrong, or this save's AuroraDB.db is not the one at " + _dbPath + ".");
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                // Unconditional log -- a DB write failure must never be invisible.
                if (Owner != null) Owner.LogError("[UntidalLock] Direct DB persist failed: " + e);
            }
        }

        // ------------------------------------------------------------------ Safe Field Accessors

        private static bool IsBodyTidallyLocked(global::lr body)
        {
            try
            {
                FieldInfo fld = AccessTools.Field(typeof(global::lr), "bx");
                if (fld != null && fld.FieldType == typeof(bool))
                {
                    object val = fld.GetValue(body);
                    if (val is bool b) return b;
                }
            }
            catch { }
            return false;
        }

        private static void SetTidalLockState(global::lr body, bool state)
        {
            try
            {
                FieldInfo fld = AccessTools.Field(typeof(global::lr), "bx");
                if (fld != null && fld.FieldType == typeof(bool))
                {
                    fld.SetValue(body, state);
                }
            }
            catch { }
        }

        private static double GetDoubleField(object target, string fieldName)
        {
            try
            {
                FieldInfo fld = AccessTools.Field(target.GetType(), fieldName);
                if (fld != null)
                {
                    object val = fld.GetValue(target);
                    if (val is double d) return d;
                    if (val is decimal dec) return (double)dec;
                    if (val is float f) return (double)f;
                    if (val is int i) return (double)i;
                }
            }
            catch { }
            return 0.0;
        }

        private static void SetDoubleField(object target, string fieldName, double value)
        {
            try
            {
                FieldInfo fld = AccessTools.Field(target.GetType(), fieldName);
                if (fld != null)
                {
                    if (fld.FieldType == typeof(double)) fld.SetValue(target, value);
                    else if (fld.FieldType == typeof(decimal)) fld.SetValue(target, (decimal)value);
                    else if (fld.FieldType == typeof(float)) fld.SetValue(target, (float)value);
                }
            }
            catch { }
        }

        private static int? GetIntField(object target, string fieldName)
        {
            try
            {
                FieldInfo fld = AccessTools.Field(target.GetType(), fieldName);
                if (fld != null)
                {
                    object val = fld.GetValue(target);
                    if (val is int i) return i;
                    if (val is long l) return (int)l;
                }
            }
            catch { }
            return null;
        }

        // ------------------------------------------------------------------ Helpers

        private static void DeductFleetFuel(global::gj fleet, decimal amount)
        {
            if (fleet.g == null) return;

            decimal remaining = amount;
            foreach (global::a5 ship in fleet.g)
            {
                if (ship == null || ship.cc <= 0m) continue;

                if (ship.cc >= remaining)
                {
                    ship.cc -= remaining;
                    break;
                }
                else
                {
                    remaining -= ship.cc;
                    ship.cc = 0m;
                }
            }
        }

        private static string SafePopName(global::i7 pop)
        {
            try { return pop.PopName ?? "<unnamed>"; }
            catch { return "<unknown>"; }
        }

        private static void LogOnce(string message)
        {
            if (_loggedError || Owner == null) return;
            _loggedError = true;
            Owner.LogError(message);
        }
    }
}
