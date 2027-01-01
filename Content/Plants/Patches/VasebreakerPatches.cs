using HarmonyLib;
using Il2CppReloaded.Gameplay;
using MelonLoader;
using MelonLoader.Utils;
using PvZReCoreLib.Content.Plants.ZombieCards;

namespace PvZReCoreLib.Content.Plants.Patches;

// Custom plants and hypnotized zombie cards in Vasebreaker.
//
// The game fills the vases once per stage (Challenge.ScaryPotterPopulate, from InitLevel and, in Endless, from
// PuzzleNextStageClear). Afterwards some of the SEED vases get a different seed: same number of vases, same
// zombies, same sun. Opening such a vase drops an ordinary usable packet of that seed, and picking it up and
// planting it is the game's own path. A custom SeedType number is handed out in registration order, so a
// mid-level save made before a mod update can come back with a different plant in a vase.

// Settings: Mods\CoreLib\Vasebreaker.cfg (needs no other mod); the BloomEngine page writes into it.
internal static class VasebreakerSettings
{
    private const int PlantDefault = 25;
    private const int ZombieDefault = 10;
    private const int BigDefault = 25;

    private static MelonPreferences_Category _category;
    private static MelonPreferences_Entry<int> _plants;
    private static MelonPreferences_Entry<int> _zombies;
    private static MelonPreferences_Entry<int> _big;
    private static MelonPreferences_Entry<bool> _adventure;

    // Percent of the seed vases that hold a custom plant / a zombie card.
    internal static int PlantPercent => Clamp(_plants?.Value ?? PlantDefault);
    internal static int ZombiePercent => Clamp(_zombies?.Value ?? ZombieDefault);

    // How often a Gargantuar or flag horde card is picked, relative to an ordinary card (100 = as often).
    internal static int BigPercent => Clamp(_big?.Value ?? BigDefault);

    // Also change the Adventure level's vases.
    internal static bool Adventure => _adventure?.Value ?? false;

    private static int Clamp(int value) => Math.Max(0, Math.Min(100, value));

    internal static void SetPlantPercent(int value) => Write(_plants, value);
    internal static void SetZombiePercent(int value) => Write(_zombies, value);
    internal static void SetBigPercent(int value) => Write(_big, value);
    internal static void SetAdventure(bool value) => Write(_adventure, value);

    internal static void Init()
    {
        try
        {
            _category = MelonPreferences.CreateCategory("CoreLib_Vasebreaker", "CoreLib Vasebreaker");
            _category.SetFilePath(Path.Combine(MelonEnvironment.ModsDirectory, "CoreLib", "Vasebreaker.cfg"));

            _plants = _category.CreateEntry("CustomPlantChance", PlantDefault, "Vasebreaker: percent (0-100) of the seed vases that hold a custom plant. 0 = never.");
            _zombies = _category.CreateEntry("ZombieCardChance", ZombieDefault, "Vasebreaker: percent (0-100) of the seed vases that hold a hypnotized zombie card. 0 = never.");
            _big = _category.CreateEntry("BigZombieChance", BigDefault, "Vasebreaker: how often (0-100) a Gargantuar or flag horde card turns up compared with an ordinary zombie card. 0 = never, 100 = as often. The Giga Gargantuar is a quarter of this.");
            _adventure = _category.CreateEntry("AdventureToo", false, "Vasebreaker: also change the vases of the Adventure level.");

            _category.SaveToFile(false);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Vasebreaker settings could not be set up, using the defaults: {e.Message}");
        }
    }

    private static void Write<T>(MelonPreferences_Entry<T> entry, T value)
    {
        try
        {
            if (entry != null && !EqualityComparer<T>.Default.Equals(entry.Value, value))
            {
                entry.Value = value;
                _category?.SaveToFile(false);
            }
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Could not write a Vasebreaker setting to Vasebreaker.cfg: {e.Message}");
        }
    }
}

internal static class VasebreakerCustomSeeds
{
    internal static void Swap(Challenge challenge)
    {
        var board = challenge?.mBoard;
        var app = challenge?.mApp;
        if (board?.m_gridItems?.m_list == null || app == null || !Applies(app))
        {
            return;
        }

        int plantPercent = VasebreakerSettings.PlantPercent;
        int zombiePercent = VasebreakerSettings.ZombiePercent;
        if (plantPercent + zombiePercent <= 0)
        {
            return;
        }

        var plants = new List<SeedType>();
        var zombies = new List<(SeedType seed, int weight)>();
        Candidates(board.StageHasRoof(), board.StageHasPool(), plants, zombies);
        int totalWeight = 0;
        foreach (var card in zombies)
        {
            totalWeight += card.weight;
        }

        int vases = 0, swappedPlants = 0, swappedZombies = 0;
        foreach (var item in board.m_gridItems.m_list)
        {
            var vase = item.mItem;
            if (vase == null || vase.mDead || vase.mGridItemType != GridItemType.ScaryPot
                || vase.mScaryPotType != ScaryPotType.Seed || IsNeeded(vase.mSeedType))
            {
                continue;
            }

            vases++;

            // One roll over 100: custom plants first, then zombie cards, the rest keeps the level's own seed.
            int roll = UnityEngine.Random.Range(0, 100);
            if (roll < plantPercent)
            {
                if (plants.Count > 0)
                {
                    vase.mSeedType = plants[UnityEngine.Random.Range(0, plants.Count)];
                    swappedPlants++;
                }
            }
            else if (roll < plantPercent + zombiePercent && totalWeight > 0)
            {
                vase.mSeedType = PickWeighted(zombies, totalWeight);
                swappedZombies++;
            }
        }

        MelonLogger.Msg($"[CoreLib] Vasebreaker: of {vases} seed vases, {swappedPlants} hold a custom plant and {swappedZombies} a zombie card.");
    }

    // The Vasebreaker puzzles and Endless; the Adventure level only when the player asks for it.
    private static bool Applies(Il2CppReloaded.TreeStateActivities.GameplayActivity app)
    {
        var mode = app.GameMode;
        if (mode >= GameMode.ScaryPotter1 && mode <= GameMode.ScaryPotterEndless)
        {
            return true;
        }

        return VasebreakerSettings.Adventure && app.IsAdventureMode();
    }

    // The level's answers to its Gargantuars and its light in the dark: never replaced, so it stays winnable.
    private static bool IsNeeded(SeedType seedType)
    {
        return seedType is SeedType.Cherrybomb or SeedType.Squash or SeedType.Jalapeno or SeedType.Potatomine or SeedType.Plantern;
    }

    private static void Candidates(bool roof, bool pool, List<SeedType> plants, List<(SeedType seed, int weight)> zombies)
    {
        int big = VasebreakerSettings.BigPercent;
        foreach (var seedType in CustomContentRegistry.GetAllCustomPlantTypes())
        {
            var definition = CustomContentRegistry.GetCustomPlantDefinition(seedType);
            if (definition?.TryCast<CustomZombieCardDefinition>() is { } card)
            {
                if (card.m_notInRandomPools || (card.m_placement == ZombieCardPlacement.Water && !pool))
                {
                    continue;
                }

                int weight = card.m_zombieType == ZombieType.RedeyeGargantuar ? big / 4
                    : card.m_zombieType == ZombieType.Gargantuar || card.m_announceHorde ? big
                    : 100;
                if (weight > 0)
                {
                    zombies.Add((seedType, weight));
                }

                continue;
            }

            if (definition?.TryCast<CustomPlantDefinition>() is { } plant
                && (plant.m_notInVase || (roof && (plant.m_notOnRoof || plant.m_requiresGround))))
            {
                continue;
            }

            plants.Add(seedType);
        }
    }

    private static SeedType PickWeighted(List<(SeedType seed, int weight)> cards, int totalWeight)
    {
        int roll = UnityEngine.Random.Range(0, totalWeight);
        foreach (var card in cards)
        {
            roll -= card.weight;
            if (roll < 0)
            {
                return card.seed;
            }
        }

        return cards[cards.Count - 1].seed;
    }
}

[HarmonyPatch(typeof(Challenge), nameof(Challenge.ScaryPotterPopulate))]
public class Challenge_ScaryPotterPopulate_CustomSeeds_Patch
{
    public static void Postfix(Challenge __instance)
    {
        try
        {
            VasebreakerCustomSeeds.Swap(__instance);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Vasebreaker custom seeds failed: {e.Message}");
        }
    }
}
