using HarmonyLib;
using Il2CppReloaded.Gameplay;
using MelonLoader;
using UnityEngine;

namespace PvZReCoreLib.Content.Plants.ZombieCards;

// Zombies fighting Dr. Zomboss: hypnotized zombies (a card's zombie, or one a Hypno-shroom turned) against him, and
// enemy zombies against a hypnotized one (the card of HypnotizedZomboss). One set of rules for both.
//
// Zombie.FindZombieTarget (the search a zombie runs for something to bite) cannot find him: it wants the target in
// the SAME ROW with 20 px of horizontal overlap between the biter's attack rectangle and the target's body
// rectangle, and the boss does not stand in a lane. What counts instead is what is on screen (read off the game's
// own Zombie_boss skeleton):
//  - head down (BossHeadEnter..BossHeadSpit): only his face and cockpit are drawn, over every lane;
//  - standing (idle, spawning, bungees, dropping the RV): both feet are planted in the rightmost column, one in
//    the top lanes and one lower down (our own boss: the leftmost column);
//  - stomping: one foot is up in the air (the rear one for the two top stomp rows, the front one otherwise);
//  - arriving and pulling his head back up: nothing to bite.
// So the postfix below hands him to a zombie whose attack rectangle overlaps his hitbox by 20 px and whose lane has
// one of those parts in it. The bite itself is native (Zombie.EatZombie -> TakeDamage(4) every 4 ticks, 100 a
// second); Zombie_EatZombie_Zomboss_Patch adds the extra on his face and the blink that shows he is being hurt.
// Zombies that never bite are dealt with where they attack: the Gargantuar's smash (HypnotizedGargantuarPatches)
// and the Zomboni running into him (HypnotizedZamboniPatches).
internal static class HypnotizedBossBite
{
    private const float MinOverlap = 20f;

    // Where an enemy boss is drawn and hit: the game's own hitbox of him (x 700, y 80, 90 x 430), which the feet and
    // the face agree with. Our own stands on the left, so his is the mirror image (x 10..100). Not
    // Zombie.GetZombieRect: that mirrors a mind-controlled zombie about its own width, which puts him off the lawn.
    private const float BoxLeft = 700f;
    private const float BoxRight = 790f;

    // The two feet as drawn (top and bottom, px), and the grid column an enemy boss' stand in (ours: column 0).
    private const float RearFootTop = 80f;
    private const float RearFootBottom = 260f;
    private const float FrontFootTop = 290f;
    private const float FrontFootBottom = 510f;
    private const int FootColumn = 8;

    // A bite on his face adds this to the native 4: 300 a second instead of 100.
    private const int FaceBiteBonus = 8;

    // Bypasses a shield, no hit flash of its own (the flags Zombie.EatZombie bites with).
    private const DamageFlags BiteFlags = (DamageFlags)9;

    // A fireball or iceball of one Zomboss rolling into the other (a Gargantuar's smash is 1500 too).
    private const int BallDamage = 1500;

    // The hit flash (Zombie.mJustGotShotCounter, ticks left), as a blink: bites land all the time, so setting it
    // on every one would only leave him permanently bright.
    private const int BlinkPeriod = 60;
    private const int BlinkTicks = 20;

    // What the log has already said about each side's boss on the board (the zombie object is pooled: a lower age
    // means a new fight). Index: 0 = the enemy's, 1 = ours.
    private static readonly IntPtr[] _fightBoss = new IntPtr[2];
    private static readonly int[] _fightAge = new int[2];
    private static readonly bool[] _loggedHit = new bool[2];
    private static readonly bool[] _loggedMiss = new bool[2];

    internal static bool IsHeadDown(ZombiePhase phase)
    {
        return phase >= ZombiePhase.BossHeadEnter && phase <= ZombiePhase.BossHeadSpit;
    }

    private static bool IsOnHisFeet(ZombiePhase phase)
    {
        return phase == ZombiePhase.BossIdle
            || phase == ZombiePhase.BossSpawning
            || phase == ZombiePhase.BossStomping
            || phase == ZombiePhase.BossBungeesEnter
            || phase == ZombiePhase.BossBungeesDrop
            || phase == ZombiePhase.BossBungeesLeave
            || phase == ZombiePhase.BossDropRV;
    }

    // Is there a part of him to hit in this lane right now?
    private static bool PartInLane(Zombie boss, Board board, int row)
    {
        var phase = boss.mZombiePhase;
        if (IsHeadDown(phase))
        {
            return true;
        }

        if (!IsOnHisFeet(phase))
        {
            return false;
        }

        int column = boss.mMindControlled ? 0 : FootColumn;
        float rowHeight = board.GridToPixelY(column, 1) - board.GridToPixelY(column, 0);
        float centre = board.GridToPixelY(column, row) + rowHeight / 2f;
        bool rear = centre >= RearFootTop && centre <= RearFootBottom;
        bool front = centre >= FrontFootTop && centre <= FrontFootBottom;

        if (phase == ZombiePhase.BossStomping)
        {
            // Stomp rows 0 and 1 are the rear foot's, 2 and 3 the front foot's.
            if (boss.mTargetRow <= 1)
            {
                rear = false;
            }
            else
            {
                front = false;
            }
        }

        return rear || front;
    }

    // The Zomboss of one side on the board, or null. A scan of the zombies: for rare calls only.
    internal static Zombie FindBoss(Board board, bool hypnotized)
    {
        var all = board.m_zombies;
        for (int i = 0; i < all.Count; i++)
        {
            var z = all[i];
            if (z != null && z.mZombieType == ZombieType.Boss && z.mMindControlled == hypnotized && !z.IsDeadOrDying())
            {
                return z;
            }
        }

        return null;
    }

    // The Zomboss of the other side that 'attacker' can hit from where it is, or null.
    internal static Zombie Reachable(Zombie attacker)
    {
        var board = attacker.mBoard;
        if (board == null)
        {
            return null;
        }

        // For our side the game's lookup gives the enemy one; ours we keep ourselves.
        var boss = attacker.mMindControlled ? board.GetBossZombie() : HypnotizedZomboss.Current;
        if (boss == null || boss.Pointer == attacker.Pointer || boss.mMindControlled == attacker.mMindControlled || boss.IsDeadOrDying())
        {
            return null;
        }

        float left = BoxLeft, right = BoxRight;
        if (boss.mMindControlled)
        {
            left = HypnotizedZomboss.MirrorSum - BoxRight + HypnotizedZomboss.DrawNudgeX;
            right = HypnotizedZomboss.MirrorSum - BoxLeft + HypnotizedZomboss.DrawNudgeX;
        }

        Rect attack = attacker.GetZombieAttackRect();
        float overlap = Mathf.Min(attack.x + attack.width, right) - Mathf.Max(attack.x, left);
        if (overlap < MinOverlap)
        {
            return null;
        }

        if (!PartInLane(boss, board, attacker.mRow))
        {
            int side = Watch(boss);
            if (!_loggedMiss[side])
            {
                _loggedMiss[side] = true;
                MelonLogger.Msg($"[CoreLib] Zomboss: {Name(attacker)} (lane {attacker.mRow}) is at him with nothing to hit there (phase {boss.mZombiePhase}).");
            }

            return null;
        }

        return boss;
    }

    // What FindZombieTarget should answer for a zombie that found nothing else to bite.
    internal static Zombie Choose(Zombie biter)
    {
        switch (biter.mZombieType)
        {
            // Never bite (Zombie.CheckIfPreyCaught); some of them ask FindZombieTarget for other reasons.
            case ZombieType.Boss:
            case ZombieType.Gargantuar:
            case ZombieType.RedeyeGargantuar:
            case ZombieType.Zamboni:
            case ZombieType.Catapult:
            case ZombieType.Bungee:
                return null;
        }

        // A riding dolphin asks for something to jump over (HypnotizedPoolPatches), not to bite.
        if (biter.mZombiePhase == ZombiePhase.DolphinRiding || biter.IsDeadOrDying())
        {
            return null;
        }

        return Reachable(biter);
    }

    // A zombie has just bitten him (the native 4 damage is done).
    internal static void Bitten(Zombie biter, Zombie boss)
    {
        if (IsHeadDown(boss.mZombiePhase))
        {
            boss.TakeDamage(FaceBiteBonus, BiteFlags);
        }

        if (boss.mZombieAge % BlinkPeriod < BlinkTicks)
        {
            boss.mJustGotShotCounter = BlinkTicks;
        }

        Hit(biter, boss, "bites");
    }

    // The ball of 'spitter' has rolled to the other side's end of the lawn: it hits that Zomboss if a part of him
    // is in the ball's lane.
    internal static void BallHits(Zombie spitter)
    {
        var board = spitter.mBoard;
        if (board == null)
        {
            return;
        }

        var boss = spitter.mMindControlled ? FindBoss(board, false) : HypnotizedZomboss.Current;
        if (boss == null || boss.IsDeadOrDying() || !PartInLane(boss, board, spitter.mFireballRow))
        {
            return;
        }

        // What his damage starts is placed for him, not for whoever spat the ball.
        bool mirror = HypnotizedZomboss.MirrorEffects;
        HypnotizedZomboss.MirrorEffects = false;
        boss.TakeDamage(BallDamage, HypnotizedGargantuar.SmashFlags);
        boss.mJustGotShotCounter = BlinkTicks;
        HypnotizedZomboss.MirrorEffects = mirror;

        string whose = boss.mMindControlled ? "our" : "the enemy";
        MelonLogger.Msg($"[CoreLib] Zomboss: a ball hit {whose} Zomboss in lane {spitter.mFireballRow} (health {boss.mBodyHealth}/{boss.mBodyMaxHealth}).");
    }

    // One line per fight, so it can be checked from the log that the other side's zombies reach him at all.
    internal static void Hit(Zombie attacker, Zombie boss, string how)
    {
        int side = Watch(boss);
        if (_loggedHit[side])
        {
            return;
        }

        _loggedHit[side] = true;
        string part = IsHeadDown(boss.mZombiePhase) ? "face" : "foot";
        MelonLogger.Msg($"[CoreLib] Zomboss: first hit of this fight - {Name(attacker)} (lane {attacker.mRow}) {how} his {part} (phase {boss.mZombiePhase}, health {boss.mBodyHealth}/{boss.mBodyMaxHealth}).");
    }

    private static int Watch(Zombie boss)
    {
        int side = boss.mMindControlled ? 1 : 0;
        if (boss.Pointer != _fightBoss[side] || boss.mZombieAge < _fightAge[side])
        {
            _fightBoss[side] = boss.Pointer;
            _loggedHit[side] = false;
            _loggedMiss[side] = false;
        }

        _fightAge[side] = boss.mZombieAge;
        return side;
    }

    private static string Name(Zombie z)
    {
        return (z.mMindControlled ? "a hypnotized " : "an enemy ") + z.mZombieType;
    }
}

// With both on the board the game means the enemy's: its health bar, the belt of his level and the Jalapeno /
// Ice-shroom that put out his ball all ask this. Asked about once a tick; only his own level has two.
[HarmonyPatch(typeof(Board), nameof(Board.GetBossZombie))]
public class Board_GetBossZombie_PreferEnemy_Patch
{
    public static void Postfix(Board __instance, ref Zombie __result)
    {
        if (__result == null || !__result.mMindControlled || !__instance.mApp.IsFinalBossLevel())
        {
            return;
        }

        try
        {
            var enemy = HypnotizedBossBite.FindBoss(__instance, false);
            if (enemy != null)
            {
                __result = enemy;
            }
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Looking for the enemy Zomboss failed: {e.Message}");
        }
    }
}

[HarmonyPatch(typeof(Zombie), nameof(Zombie.FindZombieTarget))]
public class Zombie_FindZombieTarget_BossBite_Patch
{
    public static void Postfix(Zombie __instance, ref Zombie __result)
    {
        // Enemy zombies only have a boss to find while there is a hypnotized one (the card's).
        if (__result != null || __instance == null || (!__instance.mMindControlled && !HypnotizedZomboss.Present))
        {
            return;
        }

        try
        {
            var boss = HypnotizedBossBite.Choose(__instance);
            if (boss != null)
            {
                __result = boss;
            }
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Hypnotized zombie vs Zomboss check failed: {e.Message}");
        }
    }
}

// Runs once per bite of a zombie on a zombie (only Zombie.CheckIfPreyCaught calls it, every 4 ticks while eating).
[HarmonyPatch(typeof(Zombie), nameof(Zombie.EatZombie))]
public class Zombie_EatZombie_Zomboss_Patch
{
    public static void Postfix(Zombie __instance, Zombie theZombie)
    {
        if (__instance == null || theZombie == null || theZombie.mZombieType != ZombieType.Boss)
        {
            return;
        }

        try
        {
            HypnotizedBossBite.Bitten(__instance, theZombie);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Bite on Zomboss failed: {e.Message}");
        }
    }
}
