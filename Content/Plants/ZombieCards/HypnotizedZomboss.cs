using HarmonyLib;
using Il2CppReloaded.Gameplay;
using MelonLoader;
using UnityEngine;

namespace PvZReCoreLib.Content.Plants.ZombieCards;

// The hypnotized Dr. Zomboss card: the game's own Zombot, on our side, on any lawn. He stands on the LEFT edge and
// attacks to the right (the tile the card is played on does not matter), with three of his attacks:
//  - he drops zombies, which are replaced by hypnotized ones at the left of their lane;
//  - he rolls his fireball / iceball, which kills the enemy zombies in its way and spares plants and mowers
//    (HypnotizedBossPatches);
//  - he drops the RV on the thickest crowd of enemy zombies.
// His stomp and his bungees are switched off. Enemy zombies bite his face and feet exactly as hypnotized ones bite
// an enemy Zomboss (HypnotizedBossBite), and their Gargantuars smash him. He leaves when his health is gone or after
// three minutes.
//
// Zombot against Zombot: one of ours at a time, but the enemy's may be there too (his own level included). The game's
// Board.GetBossZombie answers with the enemy one then (Board_GetBossZombie_PreferEnemy_Patch), so the health bar, the
// belt and our Jalapeno / Ice-shroom stay about him. The two hurt each other with their balls (HypnotizedBossBite
// .BallHits), their zombies and their bites; neither RV nor stomp touches the other.
//
// Left side: the native code is written for a boss on the right and runs unchanged, in its own coordinates. Only
// what is seen and what is hit is mirrored about the lawn's centre (board x 400; the lawn, 40..760, is symmetric):
//  - his picture: the overlay matrix, after every Zombie.UpdateReanim (MirrorDrawing);
//  - the fireball/iceball: its picture and the tiles it kills in (HypnotizedBossBall);
//  - the particles of his own update and of the ball (MirrorEffects);
//  - the RV: the column/row handed to the native animation are chosen so that the mirrored car is over the tiles
//    that take the damage (CarArtColumn / CarArtRow);
//  - his hitbox (HypnotizedBossBite) and the spot a dropped zombie appears at.
//
// What the native game does (Zombie.UpdateBoss, read from the decompile; nothing in it looks at mMindControlled):
//  - counters count down every tick: mSummonCounter (spawn), mBossBungeeCounter (bungees or RV), mBossStompCounter,
//    mBossHeadCounter; idle, he starts whichever reached 0, and a change of damage stage (mBossMode) starts a
//    bungee or an RV. So: the stomp counter is held up, mBossMode is kept current, and the bungee counter is our own
//    car timer (BossRVAttack is called from here, the counter never reaching 0 natively).
//  - the spawn and the RV landing are inlined in UpdateBoss: the new zombie is found afterwards (age 0 at x = 600),
//    and the landing shows as the head counter being reset to 5000. The landing flattens plants through
//    Plant.Squish, which is refused while his update runs (Plant_Squish_Patch).
//  - Zombie.DieNoLoot of a boss calls BossDie, which kills EVERY zombie on the lawn; BossStartDeath calls it too.
//    Neither may run for him: on the Zomboss level that is the win, anywhere else it clears the board.
internal static class HypnotizedZomboss
{
    private const int Health = 8000;

    // Ticks (100 a second).
    private const int LifeTicks = 18000;       // 3 minutes, the card's recharge
    private const int LifeTicksMax = 20000;    // if he is never idle to leave from
    private const int FirstCarDelay = 1500;
    private const int CarInterval = 3000;
    private const int CarRetry = 200;          // nothing to drop it on
    private const int FirstHeadDelay = 2000;
    private const int Never = 1000000;

    // The RV: two lanes by three columns, as natively; a heavy hit like the Squash's.
    private const int CarDamage = 1800;
    private const int CarColumns = 3;
    private const int CarMaxColumn = 6;

    // How often (in his age) a missing doctor is put back at most.
    private const int DriverRetry = 100;
    private static int _driverBackAt = -DriverRetry;

    // Where the native code puts a zombie he has just dropped.
    private const float NativeDropX = 600f;

    // A point at x on the right-hand (native) boss is at MirrorSum - x on ours.
    internal const float MirrorSum = 800f;

    // Moves our Zomboss (picture, hitbox, drop spot) sideways; positive = right. To be tuned from a screenshot.
    internal const float DrawNudgeX = 0f;

    // A walking zombie's picture is centred about this far right of its mPosX, mirrored or not.
    private const float ZombieCentre = 45f;

    // Set while native code of ours spawns particles in the right-hand boss' coordinates (HypnotizedBossPatches).
    internal static bool MirrorEffects;

    // The value the RV landing resets mBossHeadCounter to.
    private const int HeadCounterAfterCar = 5000;

    // The frame his update last ran in: "there is a hypnotized Zomboss on the board", without searching for him.
    private static int _seenFrame = -10;

    // His update is running (his RV must not flatten plants).
    internal static bool Updating;

    internal static bool Present => Time.frameCount - _seenFrame <= 2;

    // Him, while he is on the board (the game's GetBossZombie prefers the enemy's).
    private static Zombie _current;

    internal static Zombie Current => Present ? _current : null;

    internal struct State
    {
        public bool active;
        public ZombiePhase phase;
        public int headCounter;
        public int targetRow;
    }

    // Brings him onto the board. Null if there is one of ours already or the game refused.
    internal static Zombie Spawn(Board board)
    {
        if (HypnotizedBossBite.FindBoss(board, true) != null)
        {
            return null;
        }

        var boss = board.AddZombieInRow(ZombieType.Boss, 0, 0, false);
        if (boss == null)
        {
            MelonLogger.Warning("[CoreLib] Board.AddZombieInRow returned null for Zomboss (zombie list full?).");
            return null;
        }

        boss.StartMindControlled();
        boss.UpdateReanim(); // mirrored from the first frame on
        boss.mDroppedLoot = true;
        boss.mBodyMaxHealth = Health;
        boss.mBodyHealth = Health;
        boss.mBossStompCounter = Never;
        boss.mBossBungeeCounter = FirstCarDelay;
        boss.mBossHeadCounter = FirstHeadDelay;
        boss.mBossMode = boss.GetBodyDamageIndex();
        _seenFrame = Time.frameCount;
        _current = boss;
        MelonLogger.Msg($"[CoreLib] Hypnotized Zomboss arrives (health {Health}).");
        return boss;
    }

    // Takes him off the board without the native death (see the file header).
    private static void Retire(Zombie boss, string why)
    {
        MelonLogger.Msg($"[CoreLib] Hypnotized Zomboss leaves: {why} (health {boss.mBodyHealth}, age {boss.mZombieAge}).");
        _seenFrame = -10;
        _current = null;

        try
        {
            // Each removes only its own kind of ball.
            boss.BossDestroyIceballInRow(boss.mFireballRow);
            boss.BossDestroyFireball();
            // Not mirrored by the patch: the position is already on our side.
            boss.mApp.AddTodParticle(MirrorSum - 760f + DrawNudgeX, 250f, boss.mRenderOrder + 1, ParticleEffect.BossExplosion);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Hypnotized Zomboss exit effect failed: {e.Message}");
        }

        boss.mDroppedLoot = true;
        boss.DieNoLoot();
    }

    // Before the native update of a hypnotized boss. False = skip it (he is gone).
    internal static bool BeforeUpdate(Zombie boss, out State state)
    {
        state = default;
        _seenFrame = Time.frameCount;
        _current = boss;

        if (boss.mBodyHealth <= 1)
        {
            Retire(boss, "destroyed");
            return false;
        }

        var phase = boss.mZombiePhase;
        int age = boss.mZombieAge;
        if (age >= LifeTicks && (phase == ZombiePhase.BossIdle || age >= LifeTicksMax))
        {
            Retire(boss, "his time is up");
            return false;
        }

        KeepDriver(boss);

        boss.mBossStompCounter = Never;
        boss.mBossMode = boss.GetBodyDamageIndex();

        if (boss.mBossBungeeCounter <= 1)
        {
            if (phase == ZombiePhase.BossIdle && boss.mPhaseCounter <= 0)
            {
                StartCar(boss);
            }
            else
            {
                boss.mBossBungeeCounter = 2;
            }
        }

        state.active = true;
        state.phase = boss.mZombiePhase;
        state.headCounter = boss.mBossHeadCounter;
        state.targetRow = boss.mTargetRow;
        Updating = true;
        return true;
    }

    // The doctor in the cockpit is an animation of his own (Zombie.mSpecialHeadReanimID). The native update needs it
    // on every tick and throws without it, which left the robot frozen until its time ran out. It has been seen to go
    // missing mid-fight (what removes it is not known): put him back.
    private static void KeepDriver(Zombie boss)
    {
        var driver = boss.mApp.ReanimationTryToGet(boss.mSpecialHeadReanimID);
        if (driver != null && driver.mController != null)
        {
            return;
        }

        int age = boss.mZombieAge;
        if (boss.mController == null || (age >= _driverBackAt && age - _driverBackAt < DriverRetry))
        {
            return;
        }

        _driverBackAt = age;
        string what = driver == null ? "is gone" : "has no picture";
        MelonLogger.Warning($"[CoreLib] Hypnotized Zomboss' doctor {what} (phase {boss.mZombiePhase}, age {age}, id {(int)boss.mSpecialHeadReanimID}) - putting him back.");
        boss.BossSetupReanim();
    }

    internal static void AfterUpdate(Zombie boss, State state)
    {
        if (state.phase == ZombiePhase.BossSpawning)
        {
            ClaimDroppedZombie(boss, state.targetRow);
        }
        else if (state.phase == ZombiePhase.BossDropRV && boss.mBossHeadCounter == HeadCounterAfterCar)
        {
            // The landing also restarts his counters; keep our own timing.
            boss.mBossHeadCounter = Math.Max(0, state.headCounter - 1);
            boss.mBossBungeeCounter = CarInterval;
            CarLands(boss);
        }
    }

    private static bool IsEnemy(Zombie z)
    {
        return z != null && !z.mMindControlled && z.mZombieType != ZombieType.Boss && !z.IsDeadOrDying() && z.mPosX < 780f;
    }

    private static int RowCount(Board board)
    {
        return board.StageHasPool() ? 6 : 5;
    }

    // Is this zombie inside the RV's footprint?
    private static bool UnderCar(Board board, Zombie z, int col, int row)
    {
        if (z.mRow != row && z.mRow != row + 1)
        {
            return false;
        }

        float left = board.GridToPixelX(col, row);
        float right = left + CarColumns * 80f;
        Rect body = z.GetZombieRect();
        float centre = body.x + body.width / 2f;
        return centre >= left && centre <= right;
    }

    private static void StartCar(Zombie boss)
    {
        var board = boss.mBoard;
        var enemies = new List<Zombie>();
        var all = board.m_zombies;
        for (int i = 0; i < all.Count; i++)
        {
            var z = all[i];
            if (IsEnemy(z))
            {
                enemies.Add(z);
            }
        }

        int best = 0, bestRow = 0, bestCol = 0;
        for (int row = 0; row < RowCount(board) - 1; row++)
        {
            for (int col = 0; col <= CarMaxColumn; col++)
            {
                int count = 0;
                foreach (var z in enemies)
                {
                    if (UnderCar(board, z, col, row))
                    {
                        count++;
                    }
                }

                if (count > best)
                {
                    best = count;
                    bestRow = row;
                    bestCol = col;
                }
            }
        }

        if (best == 0)
        {
            boss.mBossBungeeCounter = CarRetry;
            return;
        }

        boss.mBossBungeeCounter = CarInterval;
        boss.BossRVAttack();

        // The game picked a random spot; its picture of the car follows these two.
        int artCol = CarArtColumn(bestCol);
        boss.mTargetCol = artCol;
        boss.mTargetRow = CarArtRow(board, bestCol, bestRow);
    }

    // The native car picture is drawn from column n at x = 80n .. 80n+230; mirrored that is 570-80n .. 800-80n, so
    // the column that puts it over the damaged columns d..d+2 (x = 40+80d .. 280+80d) is n = 7 - d, within 40 px.
    private static int CarArtColumn(int col)
    {
        return 7 - col;
    }

    // The native picture's height is (row - 1) * 85 - column * 20 (made for the right-hand side of the roof). This is
    // the row value that puts the mirrored car's bottom on the damaged lanes row..row+1 (within half a lane).
    private static int CarArtRow(Board board, int col, int row)
    {
        int n = CarArtColumn(col);
        float wanted = board.StageHasRoof()
            ? 85f * row + Math.Max(0, 4 - col) * 20f + 20f * n - 115f
            : 100f * row + 20f * n - 75f;
        return (int)Math.Round(wanted / 85f);
    }

    private static void CarLands(Zombie boss)
    {
        var board = boss.mBoard;
        // Back from the picture's column/row (which the game saves) to the damaged ones.
        int col = CarArtColumn(boss.mTargetCol), row = 0;
        for (int r = 0; r < RowCount(board) - 1; r++)
        {
            if (CarArtRow(board, col, r) == boss.mTargetRow)
            {
                row = r;
                break;
            }
        }

        var victims = new List<Zombie>();
        var all = board.m_zombies;
        for (int i = 0; i < all.Count; i++)
        {
            var z = all[i];
            if (IsEnemy(z) && UnderCar(board, z, col, row))
            {
                victims.Add(z);
            }
        }

        foreach (var victim in victims)
        {
            victim.TakeDamage(CarDamage, HypnotizedGargantuar.SmashFlags);
        }

        MelonLogger.Msg($"[CoreLib] Hypnotized Zomboss' car landed on lanes {row}-{row + 1}, from column {col}: {victims.Count} zombie(s) hit.");
    }

    // The zombie he dropped this tick is an enemy one at x = 600: swap it for a hypnotized one under our (mirrored)
    // arm.
    private static void ClaimDroppedZombie(Zombie boss, int row)
    {
        var board = boss.mBoard;
        Zombie dropped = null;
        float leftmost = float.MaxValue;
        var all = board.m_zombies;
        for (int i = 0; i < all.Count; i++)
        {
            var z = all[i];
            if (z == null || z.mMindControlled || z.mRow != row || z.mZombieType == ZombieType.Boss)
            {
                continue;
            }

            if (z.mZombieAge == 0 && Math.Abs(z.mPosX - NativeDropX) < 1f)
            {
                dropped = z;
            }
            else if (IsEnemy(z) && z.mPosX < leftmost)
            {
                leftmost = z.mPosX;
            }
        }

        if (dropped == null)
        {
            return;
        }

        var type = CardTypeFor(dropped.mZombieType);
        if (ZombieCardUtils.RowHasPool(board, row) && type != ZombieType.Normal && type != ZombieType.TrafficCone && type != ZombieType.Pail)
        {
            type = ZombieType.Pail;
        }

        // Gone before it counts for anything (DieNoLoot can drop the level award).
        dropped.mDroppedLoot = true;
        dropped.DieNoLoot();

        // Where the arm is; behind the leftmost enemy if one is already further left (a hypnotized zombie only walks
        // right). Column 0 is x = 10.
        float x = MirrorSum - NativeDropX - 2 * ZombieCentre + DrawNudgeX;
        x = Math.Max(10f, Math.Min(x, leftmost - 80f));

        var spawned = ZombieCardUtils.SpawnHypnotizedZombie(board, type, x < 50f ? 0 : 1, row);
        if (spawned != null)
        {
            spawned.mPosX = x;
            spawned.mPosY = spawned.GetPosYBasedOnRow(row);
        }
    }

    // After Zombie.UpdateReanim built the matrix of the right-hand picture: mirror it. The controller sits at the
    // zombie's mX, so board x = mX + m00 * art x + m02.
    internal static void MirrorDrawing(Zombie boss)
    {
        // The doctor in the cockpit is an animation of his own on the robot's head bone: he follows the mirrored
        // bone, but his picture has to be flipped separately.
        var driver = boss.mApp.ReanimationTryToGet(boss.mSpecialHeadReanimID);
        if (driver != null)
        {
            HypnotizedBossBall.Face(driver, true);
        }

        var controller = boss.mController;
        if (controller == null)
        {
            return;
        }

        var matrix = controller.GetOverlayMatrix();
        if (matrix.m00 <= 0f)
        {
            return; // not rebuilt since the last time
        }

        matrix.m00 = -matrix.m00;
        matrix.m02 = MirrorSum - 2f * boss.mX - matrix.m02 + DrawNudgeX;
        controller.SetOverlayMatrix(matrix);
    }

    // Only the zombies a hypnotized one of which is known to work; anything else becomes a Conehead.
    private static ZombieType CardTypeFor(ZombieType type)
    {
        switch (type)
        {
            case ZombieType.Normal:
            case ZombieType.TrafficCone:
            case ZombieType.Pail:
            case ZombieType.Door:
            case ZombieType.Newspaper:
            case ZombieType.Football:
            case ZombieType.Polevaulter:
            case ZombieType.Ladder:
            case ZombieType.JackInTheBox:
            case ZombieType.Pogo:
            case ZombieType.Dancer:
            case ZombieType.Gargantuar:
            case ZombieType.RedeyeGargantuar:
                return type;
            default:
                return ZombieType.TrafficCone;
        }
    }
}

// One zombie on the board at most runs this, so it is not a hot hook.
[HarmonyPatch(typeof(Zombie), nameof(Zombie.UpdateBoss))]
internal class Zombie_UpdateBoss_Hypnotized_Patch
{
    public static bool Prefix(Zombie __instance, out HypnotizedZomboss.State __state)
    {
        __state = default;
        if (__instance == null || !__instance.mMindControlled)
        {
            return true;
        }

        try
        {
            bool run = HypnotizedZomboss.BeforeUpdate(__instance, out __state);
            HypnotizedZomboss.MirrorEffects = __state.active;
            return run;
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Hypnotized Zomboss update failed: {e.Message}");
            return true;
        }
    }

    public static void Postfix(Zombie __instance, HypnotizedZomboss.State __state)
    {
        if (!__state.active)
        {
            return;
        }

        // What we spawn from here on is already in our own coordinates.
        HypnotizedZomboss.MirrorEffects = false;

        try
        {
            HypnotizedZomboss.AfterUpdate(__instance, __state);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Hypnotized Zomboss follow-up failed: {e.Message}");
        }
    }

    // Always runs, even if the native code threw.
    public static Exception Finalizer(Exception __exception)
    {
        HypnotizedZomboss.Updating = false;
        HypnotizedZomboss.MirrorEffects = false;
        return __exception;
    }
}

// The native death of a boss clears the whole lawn (and on the Zomboss level wins it): never for ours.
[HarmonyPatch(typeof(Zombie), nameof(Zombie.BossDie))]
internal class Zombie_BossDie_Hypnotized_Patch
{
    public static bool Prefix(Zombie __instance)
    {
        return __instance == null || !__instance.mMindControlled;
    }
}

[HarmonyPatch(typeof(Zombie), nameof(Zombie.BossStartDeath))]
internal class Zombie_BossStartDeath_Hypnotized_Patch
{
    public static bool Prefix(Zombie __instance)
    {
        return __instance == null || !__instance.mMindControlled;
    }
}
