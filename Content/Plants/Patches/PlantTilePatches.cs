using HarmonyLib;
using Il2CppReloaded.Gameplay;

namespace PvZReCoreLib.Content.Plants.Patches;

// The one addition to "may this be planted here": the native "tile is occupied" answer (NotHere) becomes Ok where PlantTiles says
// so. Postfix, so native CanPlantAt keeps every other check (graves, water, roof, Versus zones...).
[HarmonyPatch(typeof(Board), nameof(Board.CanPlantAt), new[] { typeof(int), typeof(int), typeof(SeedType) })]
public class Board_CanPlantAt_PlantTiles_Patch
{
    public static void Postfix(Board __instance, int theGridX, int theGridY, SeedType theType, ref PlantingReason __result)
    {
        if (__result != PlantingReason.NotHere)
        {
            return;
        }

        try
        {
            if (PlantTiles.CanPlant(__instance, theGridX, theGridY, theType))
            {
                __result = PlantingReason.Ok;
            }
        }
        catch (Exception e)
        {
            // Runs every frame for the cursor preview; never let a failure escape into the native caller.
            MelonLoader.MelonLogger.Error($"[CoreLib] Shared-tile CanPlantAt check failed: {e.Message}");
        }
    }
}
