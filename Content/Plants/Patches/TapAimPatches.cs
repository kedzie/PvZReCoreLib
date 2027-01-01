using HarmonyLib;
using Il2CppReloaded.Gameplay;
using Il2CppSource.Controllers;
using PvZReCoreLib.Content.Plants.Behavior;
using UnityEngine;

namespace PvZReCoreLib.Content.Plants.Patches;

// Tap-to-act for custom plants, on the game's own Cob Cannon machinery (nothing is added to a per-tick method: both patched methods only run
// when the player taps a plant / fires a cob cannon).
//
// The original: Plant.MouseDown on a plant in state CobcannonReady puts the "cob cannon target" cursor on the mouse (cursor object holds the
// plant's id); the next tap on the lawn goes through Board.MouseDownCobcannonFire to Plant.CobCannonFire(x, y), which starts the shot.
//  * A custom plant that is ready (CustomPlantBehaviorController.IsTapAimReady) is shown to MouseDown as "CobcannonReady" for the duration of
//    that one call, so the game itself arms the cursor; the real state is put back afterwards.
//  * Plant.CobCannonFire of a custom tap-aim plant never reaches the native code (it would start a cob cannon shot): the controller's
//    OnTapAimFired gets the target pixel instead.
//  * Every tap on a custom plant also reaches OnPlantTapped (instant plants).
[HarmonyPatch(typeof(Plant), nameof(Plant.MouseDown))]
public class Plant_MouseDown_TapAim_Patch
{
    private const int NoState = int.MinValue;

    // Set by the gamepad hook around its own, deliberate call (after the game's confirm handler ran): bypasses the one-tap-one-call check below.
    public static bool Force;

    // The last tap a custom plant received through Plant.MouseDown (from the game or from a hook), for the gamepad hook to see what happened.
    public static int SeenFrame = -1;
    public static IntPtr SeenPlant = IntPtr.Zero;

    public static void Prefix(ref Plant __instance, int x, int y, ref int __state)
    {
        __state = NoState;

        var controller = CustomPlantBehaviorController.GetFor(__instance);
        if (controller == null)
        {
            return;
        }

        SeenFrame = Time.frameCount;
        SeenPlant = __instance.Pointer;

        // One tap, one call: Board_MouseDown_TapPlant_Patch may already have delivered this very tap (same frame, same plant).
        if (!Force && Board_MouseDown_TapPlant_Patch.TapFrame == Time.frameCount && Board_MouseDown_TapPlant_Patch.TapPlant == __instance.Pointer)
        {
            return;
        }

        controller.OnPlantTapped(x, y);

        if (controller.UsesTapAim() && controller.IsTapAimReady())
        {
            __state = (int)__instance.mState;
            __instance.mState = PlantState.CobcannonReady;
        }
    }

    public static void Postfix(ref Plant __instance, int __state)
    {
        if (__state != NoState)
        {
            __instance.mState = (PlantState)__state;
        }
    }
}

[HarmonyPatch(typeof(Plant), nameof(Plant.CobCannonFire))]
public class Plant_CobCannonFire_TapAim_Patch
{
    public static bool Prefix(ref Plant __instance, int theTargetX, int theTargetY)
    {
        var controller = CustomPlantBehaviorController.GetFor(__instance);
        if (controller == null || !controller.UsesTapAim())
        {
            return true;
        }

        if (controller.IsTapAimReady())
        {
            controller.OnTapAimFired(theTargetX, theTargetY);
        }

        return false;
    }
}

// The game only routes a tap to Plant.MouseDown for the plants its own hit test knows (Cob Cannon and friends); a custom plant that is not
// one of them never saw the tap. So the tap is also looked for here, once per click (not per tick): with nothing in the cursor, the custom
// plant under the pointer gets Plant.MouseDown called by hand (which runs Plant_MouseDown_TapAim_Patch: OnPlantTapped, and the cursor
// arming for tap-aim plants). When the game does route the tap itself, the same-frame/same-plant check in Plant_MouseDown_TapAim_Patch
// keeps it from being delivered twice.
[HarmonyPatch(typeof(Board), nameof(Board.MouseDown))]
public class Board_MouseDown_TapPlant_Patch
{
    public static int TapFrame = -1;
    public static IntPtr TapPlant = IntPtr.Zero;

    public static void Prefix(Board __instance, int x, int y, int theClickCount, int playerIndex)
    {
        Deliver(__instance, x, y, theClickCount, playerIndex);
    }

    // Looks for a custom plant at the point (inside its rect, or on the same tile: a gamepad cursor sits on a tile, not on the plant's art) and
    // calls Plant.MouseDown on it by hand. Only with nothing in the cursor. Returns true when a plant got the tap.
    public static bool Deliver(Board board, int x, int y, int theClickCount, int playerIndex)
    {
        try
        {
            var cursor = CursorOf(board, playerIndex);
            if (cursor != null && cursor.mCursorType != CursorType.Normal)
            {
                return false;
            }

            var list = board.m_plants?.m_list;
            if (list == null)
            {
                return false;
            }

            int column = board.PixelToGridX(x, y);
            int tileRow = board.PixelToGridY(x, y);

            foreach (var item in list)
            {
                var plant = item?.mItem;
                if (plant == null || plant.mDead)
                {
                    continue;
                }

                var controller = CustomPlantBehaviorController.GetFor(plant);
                if (!IsTapPlant(controller))
                {
                    continue;
                }

                var rect = plant.GetPlantRect();
                bool inRect = x >= rect.x && x <= rect.x + rect.width && y >= rect.y && y <= rect.y + rect.height;
                if (!inRect && !(plant.mPlantCol == column && plant.mRow == tileRow))
                {
                    continue;
                }

                // One tap, one call: the same tap may reach here from both the gamepad confirm and Board.MouseDown.
                if (TapFrame == Time.frameCount && TapPlant == plant.Pointer)
                {
                    return true;
                }

                TapFrame = Time.frameCount;
                TapPlant = plant.Pointer;
                // Plant_MouseDown_TapAim_Patch skips a call when this very tap was "already delivered" (TapFrame/TapPlant, just set above):
                // this IS that delivery, so it has to get through.
                Plant_MouseDown_TapAim_Patch.Force = true;
                try
                {
                    plant.MouseDown(x, y, theClickCount, playerIndex);
                }
                finally
                {
                    Plant_MouseDown_TapAim_Patch.Force = false;
                }

                return true;
            }

        }
        catch (Exception exception)
        {
            MelonLoader.MelonLogger.Warning($"[CoreLib] Tap hook: {exception.Message}");
        }

        return false;
    }

    // The custom plant standing on a lawn tile (a plant has one tile; its controller marks it as a mod plant), or null.
    // The cursor of the player who pressed: Board.mCursorObject is player 1's only, and a second player's press has to be judged by their own
    // cursor (a seed in player 1's hand says nothing about player 2's red target).
    public static CursorObject CursorOf(Board board, int playerIndex)
    {
        try
        {
            var all = board.CursorObjects;
            if (all != null)
            {
                var cursor = all[playerIndex];
                if (cursor != null)
                {
                    return cursor;
                }
            }
        }
        catch (Exception)
        {
            // fall back to player 1's
        }

        return board.mCursorObject;
    }

    // A plant that reacts to a tap (aims, or overrides OnPlantTapped). The vanilla Lilypad and the Flowerpot carry a CoreLib controller too
    // (GetFor is not null for them), but have no tap behaviour: they must never be mistaken for the plant standing on them, or a Coconut Cannon
    // on a Lilypad gets no tap (the tile's first "custom" plant is the Lilypad).
    public static bool IsTapPlant(CustomPlantBehaviorController controller)
    {
        return controller != null
            && (controller.UsesTapAim() || GamepadCursorController_OnCursorConfirmed_TapPlant_Patch.OverridesOnPlantTapped(controller));
    }

    public static Plant FindCustomPlantOnTile(Board board, int column, int row)
    {
        var list = board.m_plants?.m_list;
        if (list == null)
        {
            return null;
        }

        foreach (var item in list)
        {
            var plant = item?.mItem;
            if (plant != null && !plant.mDead && plant.mPlantCol == column && plant.mRow == row && IsTapPlant(CustomPlantBehaviorController.GetFor(plant)))
            {
                return plant;
            }
        }

        return null;
    }

}

// The same for the gamepad. The confirm handler (GamepadCursorController._onCursorConfirmed) does its own work around the click (it calls
// Board.ClearCursor, among other things), so a tap arming the cursor BEFORE it runs is wiped again by it. So the handler runs first, untouched,
// and afterwards (Postfix), when the cursor was empty before the press and a custom plant stands on the cursor's tile:
//  * the game's own click already reached that plant (Plant.MouseDown) but the armed cursor did not survive -> arm it again;
//  * the click never reached the plant -> deliver the tap by hand.
// Runs once per button press, not per tick.
[HarmonyPatch(typeof(GamepadCursorController), "_onCursorConfirmed")]
public class GamepadCursorController_OnCursorConfirmed_TapPlant_Patch
{
    // Tile size of the lawn: Board.GridToPixelX/Y give the tile's top-left corner.
    private const int HalfCellX = 40;
    private const int HalfCellY = 50;

    private static bool pressedWithEmptyCursor;

    private static readonly System.Collections.Generic.Dictionary<Type, bool> overridesCache = new();

    // True when the controller's class (or a base below CustomPlantBehaviorController) overrides OnPlantTapped: an instant tap-to-act plant.
    internal static bool OverridesOnPlantTapped(CustomPlantBehaviorController controller)
    {
        var type = controller.GetType();
        if (!overridesCache.TryGetValue(type, out bool result))
        {
            var method = type.GetMethod("OnPlantTapped");
            result = method != null && method.DeclaringType != typeof(CustomPlantBehaviorController);
            overridesCache[type] = result;
        }

        return result;
    }

    // A controller always has a seed in hand, so on a click-to-fire plant the press has to mean one thing. The shot comes first: a
    // loaded plant fires when the seed in hand is its own, and that seed feeds it (Plant Food) only while it reloads. Another seed
    // that can be put down there right now (a pumpkin ...) is left to the game; anything else fires. False skips the game's confirm
    // handler, which would only have played the "can't plant here" sound.
    public static bool Prefix(GamepadCursorController __instance)
    {
        pressedWithEmptyCursor = false;
        try
        {
            var board = __instance.Board;
            if (board == null)
            {
                return true;
            }

            var cursor = Board_MouseDown_TapPlant_Patch.CursorOf(board, __instance.m_playerIndex);
            pressedWithEmptyCursor = cursor == null || cursor.mCursorType == CursorType.Normal;
            if (cursor != null && cursor.mCursorType == CursorType.CobCannonTarget)
            {
            }
            var gamepadCursor = __instance.m_cursor;
            if (gamepadCursor == null)
            {
                return true;
            }

            // (No line per press: every seed planted is one, and they used up the whole log budget before the interesting presses came.)

            // A packet out of a Vasebreaker vase is a seed in hand too.
            if (cursor == null || (cursor.mCursorType != CursorType.PlantFromBank && cursor.mCursorType != CursorType.PlantFromUsableCoin))
            {
                return true;
            }

            int column = gamepadCursor.m_gridX;
            int row = gamepadCursor.m_gridY;
            var plant = Board_MouseDown_TapPlant_Patch.FindCustomPlantOnTile(board, column, row);
            if (plant == null)
            {
                return true;
            }

            var controller = CustomPlantBehaviorController.GetFor(plant);
            bool aimPlant = controller != null && controller.UsesTapAim();
            bool instantPlant = controller != null && !aimPlant && OverridesOnPlantTapped(controller);
            if (!aimPlant && !instantPlant)
            {
                return true;   // a custom plant that has no tap behaviour: nothing to do
            }

            bool ready = controller.IsTapAimReady();
            bool aimReady = aimPlant && ready;
            var reason = board.CanPlantAt(column, row, cursor.mType);
            if (aimPlant && !aimReady)
            {
                return true;   // reloading: the game's "can't plant here" is the honest answer
            }

            bool shotFirst = ready && cursor.mType == plant.mSeedType;
            if (!shotFirst && reason == PlantingReason.Ok && SeedReady(board, cursor, __instance.m_playerIndex))
            {
                return true;
            }

            // The seed in hand is not going down here. An aim plant takes the seed's place in the cursor (the red target); an instant
            // plant just acts, and the seed stays in hand.
            if (aimPlant)
            {
                if (cursor.mCursorType == CursorType.PlantFromUsableCoin)
                {
                    // Puts the vase's packet back on the lawn; clearing the cursor alone would lose it.
                    board.RefreshSeedPacketFromCursor(__instance.m_playerIndex);
                }
                else
                {
                    board.ClearCursor(false, __instance.m_playerIndex);
                }
            }

            int x = board.GridToPixelX(column, row) + HalfCellX;
            int y = board.GridToPixelY(column, row) + HalfCellY;
            Plant_MouseDown_TapAim_Patch.Force = true;
            try
            {
                plant.MouseDown(x, y, 1, __instance.m_playerIndex);
            }
            finally
            {
                Plant_MouseDown_TapAim_Patch.Force = false;
            }

            return false;
        }
        catch (Exception exception)
        {
            MelonLoader.MelonLogger.Warning($"[CoreLib] Gamepad tap hook (prefix): {exception.Message}");
            return true;
        }
    }

    // Whether the seed in hand could be put down now: recharged, and enough sun. A vase's or a belt's packet always can.
    private static bool SeedReady(Board board, CursorObject cursor, int playerIndex)
    {
        try
        {
            if (cursor.mCursorType != CursorType.PlantFromBank || board.HasConveyorBeltSeedBank())
            {
                return true;
            }

            var packets = board.SeedBanks[playerIndex].SeedPackets;
            for (int i = 0; i < packets.Count; i++)
            {
                var packet = packets[i];
                if (packet != null && packet.mPacketType == cursor.mType)
                {
                    return !packet.mRefreshing && board.CanTakeSunMoney(packet.GetCost(), playerIndex);
                }
            }
        }
        catch (Exception exception)
        {
            MelonLoader.MelonLogger.Warning($"[CoreLib] Seed readiness unknown: {exception.Message}");
        }

        return true;
    }

    public static void Postfix(GamepadCursorController __instance)
    {
        if (!pressedWithEmptyCursor)
        {
            return;
        }

        pressedWithEmptyCursor = false;
        try
        {
            var board = __instance.Board;
            var gamepadCursor = __instance.m_cursor;
            if (board == null || gamepadCursor == null)
            {
                return;
            }

            int column = gamepadCursor.m_gridX;
            int row = gamepadCursor.m_gridY;
            var plant = Board_MouseDown_TapPlant_Patch.FindCustomPlantOnTile(board, column, row);
            if (plant == null)
            {
                return;
            }

            var controller = CustomPlantBehaviorController.GetFor(plant);
            bool nativeTapSeen = Plant_MouseDown_TapAim_Patch.SeenFrame == Time.frameCount && Plant_MouseDown_TapAim_Patch.SeenPlant == plant.Pointer;
            var cursor = Board_MouseDown_TapPlant_Patch.CursorOf(board, __instance.m_playerIndex);
            bool armed = cursor != null && cursor.mCursorType == CursorType.CobCannonTarget;
            bool wantsArming = controller != null && controller.UsesTapAim() && controller.IsTapAimReady();


            if (nativeTapSeen && (!wantsArming || armed))
            {
                return;   // the game handled it, and nothing was lost
            }

            int x = board.GridToPixelX(column, row) + HalfCellX;
            int y = board.GridToPixelY(column, row) + HalfCellY;
            Plant_MouseDown_TapAim_Patch.Force = true;
            try
            {
                plant.MouseDown(x, y, 1, __instance.m_playerIndex);
            }
            finally
            {
                Plant_MouseDown_TapAim_Patch.Force = false;
            }

        }
        catch (Exception exception)
        {
            MelonLoader.MelonLogger.Warning($"[CoreLib] Gamepad tap hook (postfix): {exception.Message}");
        }
    }
}
