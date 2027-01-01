using HarmonyLib;
using Il2CppReloaded;
using Il2CppReloaded.Gameplay;
using Il2CppReloaded.Services;
using MelonLoader;
using MelonLoader.Utils;
using PvZReCoreLib.Content.Plants.ZombieCards;

namespace PvZReCoreLib.Content.Plants.Patches;

// Custom plants in the Zen Garden, and how often plant presents drop.
//
// Custom plants are a bonus (to collect and sell): EXTRA presents with their own rate, rolled next to the game's. They
// never take the place of one of the game's presents and never count for the collection achievement. The game's own
// presents can be made more frequent, and "help collect all" swaps a duplicate for a missing plant, visibly, in
// Coin.CoinInitialize: the game picks a present's plant from the area played (day, night, pool, fog, roof - 8, 8, 8, 8 and
// 6 plants in SeedType blocks of eight; the endless modes pick from all of them), and the swap stays inside it.
//
// The game's save never holds a custom SeedType: those numbers are handed out in registration order (a mod update moves
// them), a save without the mod would not know them, and the game's "collected" list is only as long as its own plants.
// A custom potted plant is saved as a Marigold (which the achievement ignores) and remembered by name in
// Mods\CoreLib\ZenGardenPlants.txt. Without the mod, or without that file, there is a Marigold in the pot. A custom
// present on the ground is a Marigold present carrying a tag (PottedPlant.mTimesFed = -SeedType, unused by a coin).
//
// Potted custom plants do nothing: Plant_PlantUpdate_Patch.IsOutOfPlay counts the Zen Garden as out of play.

// Settings: Mods\CoreLib\ZenGarden.cfg (needs no other mod); the BloomEngine page writes into it.
internal static class ZenGardenSettings
{
    private const int PresentsDefault = 1;
    private const int CustomDefault = 1;

    private static MelonPreferences_Category _category;
    private static MelonPreferences_Entry<int> _presents;
    private static MelonPreferences_Entry<int> _custom;
    private static MelonPreferences_Entry<bool> _help;

    // How many times more often one of the game's plant presents drops (1 = the game's own odds).
    internal static int Presents => Math.Max(1, Math.Min(100, _presents?.Value ?? PresentsDefault));

    // Extra presents holding a custom plant, as a multiple of the game's own present odds (0 = none).
    internal static int CustomPresents => Math.Max(0, Math.Min(100, _custom?.Value ?? CustomDefault));

    internal static bool HelpCollection => _help?.Value ?? true;

    internal static void SetPresents(int value) => Write(_presents, value);
    internal static void SetCustomPresents(int value) => Write(_custom, value);
    internal static void SetHelpCollection(bool value) => Write(_help, value);

    internal static void Init()
    {
        try
        {
            _category = MelonPreferences.CreateCategory("CoreLib_ZenGarden", "CoreLib Zen Garden");
            _category.SetFilePath(Path.Combine(MelonEnvironment.ModsDirectory, "CoreLib", "ZenGarden.cfg"));

            _presents = _category.CreateEntry("PresentMultiplier", PresentsDefault, "Zen Garden: how many times more often one of the game's plant presents drops (1-100). 1 = the game's own odds.");
            _custom = _category.CreateEntry("CustomPresentMultiplier", CustomDefault, "Zen Garden: extra presents holding a custom plant (0-100), as a multiple of the game's own present odds. 1 = about as many as the game's, 0 = none.");
            _help = _category.CreateEntry("HelpCollectionAchievement", true, "Zen Garden: a present holding a plant you already have gets one you are missing instead.");

            _category.SaveToFile(false);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Zen Garden settings could not be set up, using the defaults: {e.Message}");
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
            MelonLogger.Warning($"[CoreLib] Could not write a Zen Garden setting to ZenGarden.cfg: {e.Message}");
        }
    }
}

internal static class ZenGardenCustomPlants
{
    // What a custom plant is saved as.
    private const SeedType Backing = SeedType.Marigold;

    // Set while the extra roll creates its present (Coin.CoinInitialize runs inside Board.AddCoin).
    internal static bool NextPresentIsCustom;


    // Profiles whose pots have been turned back into custom plants since they were loaded.
    private static readonly HashSet<IntPtr> restored = new();

    // Lines of the file that could not be matched to a plant yet (its mod is not installed): kept as they are.
    private static readonly List<string> unresolved = new();

    private static string FilePath => Path.Combine(MelonEnvironment.ModsDirectory, "CoreLib", "ZenGardenPlants.txt");

    private static IUserService Users => AppCore.GetService<IUserService>();

    // Name <-> SeedType for every plant that can be potted. The name is the definition's class, numbered when two share one.
    private static Dictionary<string, SeedType> Names()
    {
        var names = new Dictionary<string, SeedType>();
        var seen = new Dictionary<string, int>();
        foreach (var seedType in CustomContentRegistry.GetAllCustomPlantTypes().OrderBy(t => (int)t))
        {
            var definition = CustomContentRegistry.GetCustomPlantDefinition(seedType);
            if (definition == null || definition.TryCast<CustomZombieCardDefinition>() != null)
            {
                continue;
            }

            var name = definition.GetIl2CppType().Name;
            seen.TryGetValue(name, out int count);
            seen[name] = count + 1;
            names[count == 0 ? name : $"{name}#{count}"] = seedType;
        }

        return names;
    }

    // The plants the collection achievement still needs: every one below Gatling Pea except Flower Pot and Marigold.
    private static List<SeedType> Missing(UserProfile profile)
    {
        var missing = new List<SeedType>();
        var collected = profile?.mCollectedZenGardenPlants;
        if (collected == null)
        {
            return missing;
        }

        for (int i = 0; i < (int)SeedType.Gatlingpea && i < collected.Length; i++)
        {
            var seedType = (SeedType)i;
            if (seedType != SeedType.Marigold && seedType != SeedType.Flowerpot && !collected[i])
            {
                missing.Add(seedType);
            }
        }

        return missing;
    }

    private static SeedType PickFrom(List<SeedType> seeds) => seeds[UnityEngine.Random.Range(0, seeds.Count)];

    // The plants this level's presents can hold; null where the game picks from all of them.
    private static List<SeedType> Area(Coin coin, List<SeedType> seeds)
    {
        var app = coin.mApp;
        var board = coin.mBoard;
        if (app == null || board == null || (int)board.mBackground > (int)BackgroundType.Roof
            || app.IsSurvivalEndless(app.GameMode) || app.IsEndlessIZombie(app.GameMode) || app.IsEndlessScaryPotter(app.GameMode))
        {
            return null;
        }

        return seeds.Where(s => (int)s / 8 == (int)board.mBackground).ToList();
    }

    // A plant present has just appeared with the game's own pick in it.
    internal static void Fill(Coin coin)
    {
        var spec = coin.mPottedPlantSpec;
        if (spec == null)
        {
            return;
        }

        if (NextPresentIsCustom)
        {
            var plants = Names().Values.ToList();
            if (plants.Count > 0)
            {
                spec.mSeedType = Backing;
                spec.mTimesFed = -(int)PickFrom(plants);
            }

            return;
        }

        var profile = Users?.ActiveUserProfile;
        if (!ZenGardenSettings.HelpCollection || profile == null)
        {
            return;
        }

        var missing = Missing(profile);
        if (missing.Contains(spec.mSeedType))
        {
            return;
        }

        // Everything of this area is collected: the game's pick stays.
        var wanted = Area(coin, missing) ?? missing;
        if (wanted.Count > 0)
        {
            spec.mSeedType = PickFrom(wanted);
        }
    }

    // The Marigold pot the game just added for a custom present shows the custom plant.
    // Makes a Marigold pot carrying a present's tag into the custom plant the tag names.
    internal static bool Adopt(PottedPlant pot)
    {
        if (pot == null || pot.mSeedType != Backing || pot.mTimesFed >= 0)
        {
            return false;
        }

        var custom = (SeedType)(-pot.mTimesFed);
        if (!CustomContentRegistry.IsValidCustomPlantType(custom))
        {
            return false;
        }

        pot.mSeedType = custom;
        pot.mTimesFed = 0;
        pot.mDrawVariation = DrawVariation.Normal;
        MelonLogger.Msg($"[CoreLib] Zen Garden: new potted plant {custom}.");
        return true;
    }

    // Turns the saved Marigolds back into the custom plants the file names. Once per loaded profile.
    internal static void Restore(UserProfile profile)
    {
        if (profile?.mPottedPlant == null || restored.Contains(profile.Pointer))
        {
            return;
        }

        var names = Names();
        if (names.Count == 0)
        {
            return;     // plants not registered yet: try again at the next chance
        }

        restored.Add(profile.Pointer);

        try
        {
            if (!File.Exists(FilePath))
            {
                return;
            }

            var guid = profile.mGuid ?? "";
            foreach (var line in File.ReadAllLines(FilePath))
            {
                var part = line.Split('\t');
                if (part.Length != 6 || part[0] != guid)
                {
                    continue;
                }

                int index = int.Parse(part[1]);
                var pot = index < profile.mNumPottedPlants ? profile.mPottedPlant[index] : null;
                if (pot == null || pot.mSeedType != Backing || (int)pot.mWhichZenGarden != int.Parse(part[2])
                    || pot.mX != int.Parse(part[3]) || pot.mY != int.Parse(part[4]))
                {
                    continue;   // moved or sold while the mod was away: it stays a Marigold
                }

                if (!names.TryGetValue(part[5], out var custom))
                {
                    unresolved.Add(line);
                    continue;
                }

                pot.mSeedType = custom;
            }
        }
        catch (Exception e)
        {
            MelonLogger.Error($"[CoreLib] Zen Garden: could not read {FilePath}: {e.Message}");
        }
    }

    // Before a save: every custom pot goes back to a Marigold, and the file records which is which.
    // Returns what to put back afterwards.
    internal static List<(PottedPlant pot, SeedType custom)> Hide(Il2CppSystem.Collections.Generic.List<UserProfile> profiles)
    {
        var hidden = new List<(PottedPlant, SeedType)>();
        if (profiles == null)
        {
            return hidden;
        }

        var lines = new List<string>();
        var bySeed = Names().ToDictionary(pair => pair.Value, pair => pair.Key);
        if (bySeed.Count == 0)
        {
            return hidden;      // nothing of ours can be in the pots yet, and the file must not be emptied
        }

        var loaded = new HashSet<string>();
        foreach (var profile in profiles)
        {
            if (profile?.mPottedPlant == null)
            {
                continue;
            }

            Restore(profile);
            loaded.Add(profile.mGuid ?? "");
            for (int i = 0; i < profile.mNumPottedPlants; i++)
            {
                var pot = profile.mPottedPlant[i];
                if (pot == null || !bySeed.TryGetValue(pot.mSeedType, out var name))
                {
                    continue;
                }

                hidden.Add((pot, pot.mSeedType));
                pot.mSeedType = Backing;
                lines.Add(string.Join("\t", profile.mGuid ?? "", i, (int)pot.mWhichZenGarden, pot.mX, pot.mY, name));
            }
        }

        try
        {
            // Keep the lines of profiles that are not loaded, and of plants whose mod is missing.
            if (File.Exists(FilePath))
            {
                lines.AddRange(File.ReadAllLines(FilePath).Where(line => !loaded.Contains(line.Split('\t')[0])));
            }

            lines.AddRange(unresolved);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllLines(FilePath + ".tmp", lines);
            File.Move(FilePath + ".tmp", FilePath, true);
        }
        catch (Exception e)
        {
            MelonLogger.Error($"[CoreLib] Zen Garden: could not write {FilePath}: {e.Message}");
        }

        return hidden;
    }
}

// A plant present appears (the game has just picked its plant).
[HarmonyPatch(typeof(Coin), nameof(Coin.CoinInitialize))]
public class Coin_CoinInitialize_ZenGarden_Patch
{
    public static void Postfix(Coin __instance)
    {
        if (__instance.mType == CoinType.PresentPlant)
        {
            ZenGardenCustomPlants.Fill(__instance);
        }
    }
}

// A collected present becomes a pot through ZenGarden.AddPottedPlant (AttemptNewPlantUserdata is only Crazy Dave's shop).
[HarmonyPatch(typeof(ZenGarden), nameof(ZenGarden.AddPottedPlant))]
public class ZenGarden_AddPottedPlant_CustomPlants_Patch
{
    public static void Prefix(PottedPlant __0, out (int tag, int pots) __state)
    {
        var profile = AppCore.GetService<IUserService>()?.ActiveUserProfile;
        __state = (__0?.mTimesFed ?? 0, profile?.mNumPottedPlants ?? 0);
    }

    public static void Postfix((int tag, int pots) __state)
    {
        var profile = AppCore.GetService<IUserService>()?.ActiveUserProfile;
        if (__state.tag >= 0 || profile?.mPottedPlant == null || profile.mNumPottedPlants <= __state.pots)
        {
            return;     // an ordinary plant, or no pot was added
        }

        var pot = profile.mPottedPlant[profile.mNumPottedPlants - 1];
        if (pot != null)
        {
            pot.mTimesFed = __state.tag;
        }

        if (!ZenGardenCustomPlants.Adopt(pot))
        {
            MelonLogger.Warning($"[CoreLib] Zen Garden: the new pot could not become plant {-__state.tag}, it stays as it is.");
        }
    }
}

[HarmonyPatch(typeof(UserService), "SaveProfile")]
public class UserService_SaveProfile_ZenGarden_Patch
{
    public static void Prefix(UserService __instance, out List<(PottedPlant pot, SeedType custom)> __state)
    {
        __state = ZenGardenCustomPlants.Hide(__instance.m_profileContainer?.m_userProfiles);
    }

    public static void Postfix(List<(PottedPlant pot, SeedType custom)> __state)
    {
        if (__state == null)
        {
            return;
        }

        foreach (var (pot, custom) in __state)
        {
            pot.mSeedType = custom;
        }
    }
}

[HarmonyPatch(typeof(ZenGarden), nameof(ZenGarden.ZenGardenInitLevel))]
public class ZenGarden_InitLevel_CustomPlants_Patch
{
    public static void Prefix()
    {
        ZenGardenCustomPlants.Restore(AppCore.GetService<IUserService>()?.ActiveUserProfile);
    }
}

// Extra presents on top of the game's own roll (Board.DropLootPiece: 12 in 30000 per zombie, 24 replaying Adventure,
// 3 in Survival Endless), with the game's own conditions (Adventure finished, room in the garden): more of the game's
// presents, and the custom plants' own.
[HarmonyPatch(typeof(Zombie), nameof(Zombie.DropLoot))]
public class Zombie_DropLoot_ExtraPresents_Patch
{
    public static void Postfix(Zombie __instance)
    {
        int extra = ZenGardenSettings.Presents - 1;
        int custom = ZenGardenSettings.CustomPresents;
        var board = __instance.mBoard;
        var app = board?.mApp;
        if ((extra <= 0 && custom <= 0) || app == null || app.IsVersusMode() || !board.CanDropLoot()
            || app.ZenGarden == null || !app.ZenGarden.CanDropPottedPlantLoot())
        {
            return;
        }

        int weight = app.IsSurvivalEndless(app.GameMode) ? 3
            : app.IsAdventureMode() && !app.IsFirstTimeAdventureMode() ? 24 : 12;
        if (UnityEngine.Random.Range(0, 30000) < weight * extra)
        {
            Drop(board, __instance);
        }

        if (UnityEngine.Random.Range(0, 30000) < weight * custom)
        {
            ZenGardenCustomPlants.NextPresentIsCustom = true;
            try
            {
                Drop(board, __instance);
            }
            finally
            {
                ZenGardenCustomPlants.NextPresentIsCustom = false;
            }
        }
    }

    private static void Drop(Board board, Zombie zombie)
    {
        board.AddCoin(zombie.mPosX + 40f, zombie.mPosY + 40f, CoinType.PresentPlant, CoinMotion.Coin);
    }
}
