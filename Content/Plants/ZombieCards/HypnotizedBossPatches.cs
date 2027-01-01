using HarmonyLib;
using Il2CppReloaded.Gameplay;
using Il2CppReloaded.TreeStateActivities;
using MelonLoader;
using UnityEngine;

namespace PvZReCoreLib.Content.Plants.ZombieCards;

// Dr. Zomboss' fireballs and iceballs and the hypnotized zombies (a card's zombie, or one a Hypno-shroom
// turned).
//
// Natively the ball is a Reanimation of the boss zombie (Zombie.mBossFireball, mBossFireballRow, and a flag
// that tells fire from ice). Zombie.UpdateBossFireball moves it along its row and on EVERY tick calls
// Zombie.SquishAllInSquare(PixelToGridX(ball x), row, DriveOver) - the plant-killing call - and
// LawnMower.SquishMower for the mowers it touches. Nothing in it looks at zombies, so a hypnotized zombie
// (the plant side's fighter) walked through a ball unharmed.
//
// While a (non-hypnotized) boss runs UpdateBossFireball, the tile it squishes now also kills the hypnotized
// zombies standing in it: whatever its type, a ball is lethal to plants, so it is to their fighters too. Only
// UpdateBossFireball turns this on, so a Gargantuar smash or a Squash landing (the same SquishAllInSquare)
// are not affected.
//
// Our own (hypnotized, left-hand) boss' ball runs the native code unchanged, right to left, in mirrored terms: the
// ball object is put back to its native x for the length of every native call that reads it, and shown at
// 800 - x, flipped, in between. So it rolls left to right, and the native "off the left edge" clean-up happens off
// the right edge. The tile it kills in is column 8 - (native column). The Jalapeno / Ice-shroom counters are by row
// and ball type, so they work as they do natively.
internal static class HypnotizedBossBall
{
    // Pointer of the boss whose UpdateBossFireball is running (0 = none): an enemy one, or our hypnotized one.
    internal static IntPtr Active = IntPtr.Zero;
    internal static IntPtr ActiveHypnotized = IntPtr.Zero;

    private const float TileWidth = 80f;

    // The ball object's x + this is the point the game treats as the ball (tile, height); it sits 90 above its row.
    private const float BallCentre = 75f;
    private const float BallRise = 90f;

    // The ball object's native x when the ball reaches the other side's Zomboss: its centre at x 100 of a ball
    // rolling left (ours, at 800 - x, is then at 700).
    private const float ReachedX = 100f - BallCentre;

    // Where the ball is before the native move. Call with the ball at its native x.
    internal static void Note(Zombie boss, ref HypnotizedBallState state)
    {
        var ball = boss.mBossFireball;
        if (ball != null && !ball.mDead)
        {
            state.rolling = true;
            state.x = ball.mX;
        }
    }

    // After the native move: did it just get there?
    internal static void CheckReached(Zombie boss, HypnotizedBallState state)
    {
        var ball = boss.mBossFireball;
        if (state.rolling && ball != null && !ball.mDead && state.x >= ReachedX && ball.mX < ReachedX)
        {
            HypnotizedBossBite.BallHits(boss);
        }
    }

    // The ball object is in native coordinates right now (inside one of the calls above).
    private static bool _native;

    // Before a native call that reads our ball: back to native x, unflipped. True = Leave has to undo it.
    internal static bool Enter(Zombie boss)
    {
        var ball = boss.mBossFireball;
        if (_native || ball == null || ball.mDead)
        {
            return false;
        }

        Face(ball, false);
        ball.SetPosition(HypnotizedZomboss.MirrorSum - ball.mX, ball.mY);
        _native = true;
        return true;
    }

    internal static void Leave(Zombie boss)
    {
        _native = false;
        Show(boss);
    }

    // The ball is at its native x: show it on our side.
    internal static void Show(Zombie boss)
    {
        var ball = boss.mBossFireball;
        if (_native || ball == null || ball.mDead)
        {
            return;
        }

        float x = HypnotizedZomboss.MirrorSum - ball.mX;
        ball.SetPosition(x, boss.mBoard.GetPosYBasedOnRow(x - BallCentre, boss.mFireballRow) - BallRise);
        Face(ball, true);
    }

    // Flips an animation left to right. Through its draw matrix: the game sets the transform's scale from that
    // matrix every frame, so a flip made on the transform itself does not last.
    internal static void Face(Reanimation anim, bool mirrored)
    {
        if (anim.mController == null)
        {
            return;
        }

        var matrix = anim.mController.GetOverlayMatrix();
        float width = Mathf.Abs(matrix.m00);
        matrix.m00 = mirrored ? -width : width;
        anim.mController.SetOverlayMatrix(matrix);
    }

    // Enough to kill anything, Gargantuars included.
    private const int KillDamage = 9999;

    // hypnotized = which side's zombies the ball is lethal to.
    internal static void KillInTile(Zombie boss, int col, int row, bool hypnotized)
    {
        var board = boss.mBoard;
        if (board == null)
        {
            return;
        }

        float left = board.GridToPixelX(col, row);
        float right = left + TileWidth;

        var victims = new List<Zombie>();
        var all = board.m_zombies;
        for (int i = 0; i < all.Count; i++)
        {
            var z = all[i];
            if (z == null || z.mMindControlled != hypnotized || z.mZombieType == ZombieType.Boss || z.mRow != row || z.IsDeadOrDying())
            {
                continue;
            }

            Rect body = z.GetZombieRect();
            if (body.x + body.width >= left && body.x <= right)
            {
                victims.Add(z);
            }
        }

        // What falls off the victims is at their own position, not a mirrored one.
        bool mirror = HypnotizedZomboss.MirrorEffects;
        HypnotizedZomboss.MirrorEffects = false;
        foreach (var victim in victims)
        {
            victim.TakeDamage(KillDamage, HypnotizedGargantuar.SmashFlags);
        }

        HypnotizedZomboss.MirrorEffects = mirror;
    }
}

[HarmonyPatch(typeof(Zombie), nameof(Zombie.UpdateBossFireball))]
public class Zombie_UpdateBossFireball_HypnotizedVictims_Patch
{
    public static void Prefix(Zombie __instance, out HypnotizedBallState __state)
    {
        __state = default;
        if (__instance == null)
        {
            return;
        }

        if (!__instance.mMindControlled)
        {
            HypnotizedBossBall.Active = __instance.Pointer;
            if (HypnotizedZomboss.Present)
            {
                HypnotizedBossBall.Note(__instance, ref __state);
            }

            return;
        }

        HypnotizedBossBall.ActiveHypnotized = __instance.Pointer;
        try
        {
            __state.entered = HypnotizedBossBall.Enter(__instance);
            HypnotizedBossBall.Note(__instance, ref __state);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Hypnotized Zomboss' ball failed: {e.Message}");
        }
    }

    // Always runs, even if the native code threw.
    public static Exception Finalizer(Exception __exception, Zombie __instance, HypnotizedBallState __state)
    {
        HypnotizedBossBall.Active = IntPtr.Zero;
        HypnotizedBossBall.ActiveHypnotized = IntPtr.Zero;
        if (__exception == null && __state.rolling)
        {
            try
            {
                HypnotizedBossBall.CheckReached(__instance, __state);
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[CoreLib] Zomboss' ball against Zomboss failed: {e.Message}");
            }
        }

        if (__state.entered)
        {
            HypnotizedBossBall.Leave(__instance);
        }

        return __exception;
    }
}

// The ball is created at its native spot on the right: show it on our side at once.
[HarmonyPatch(typeof(Zombie), nameof(Zombie.BossHeadSpitContact))]
public class Zombie_BossHeadSpitContact_Hypnotized_Patch
{
    public static void Postfix(Zombie __instance)
    {
        if (__instance == null || !__instance.mMindControlled)
        {
            return;
        }

        try
        {
            HypnotizedBossBall.Show(__instance);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Hypnotized Zomboss' ball failed: {e.Message}");
        }
    }
}

public struct HypnotizedBallState
{
    public bool entered;
    public bool rolling;
    public float x;
}

// What a bracket around native code of our boss has to undo.
public struct HypnotizedEffectsState
{
    public bool ours;
    public bool mirrored;
    public bool ball;
}

// The end of a ball (off the lawn, a Jalapeno or an Ice-shroom, or our boss leaving): its burst goes where the ball
// is seen. All of these are rare calls.
[HarmonyPatch]
public class Zombie_BossDestroyBall_Hypnotized_Patch
{
    public static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Zombie), nameof(Zombie.BossDestroyFireball));
        yield return AccessTools.Method(typeof(Zombie), nameof(Zombie.BossDestroyIceballInRow));
    }

    public static void Prefix(Zombie __instance, out HypnotizedEffectsState __state)
    {
        __state = default;
        if (__instance == null || !__instance.mMindControlled)
        {
            return;
        }

        __state.ours = true;
        __state.mirrored = HypnotizedZomboss.MirrorEffects;
        HypnotizedZomboss.MirrorEffects = true;
        __state.ball = HypnotizedBossBall.Enter(__instance);
    }

    public static Exception Finalizer(Exception __exception, Zombie __instance, HypnotizedEffectsState __state)
    {
        if (__state.ours)
        {
            HypnotizedZomboss.MirrorEffects = __state.mirrored;
            if (__state.ball)
            {
                HypnotizedBossBall.Leave(__instance); // still there = it was not this kind of ball
            }
        }

        return __exception;
    }
}

// His damage smoke is also started by the damage itself, outside his update.
[HarmonyPatch(typeof(Zombie), nameof(Zombie.ApplyBossSmokeParticles))]
public class Zombie_ApplyBossSmokeParticles_Hypnotized_Patch
{
    public static void Prefix(Zombie __instance, out HypnotizedEffectsState __state)
    {
        __state = default;
        if (__instance == null || !__instance.mMindControlled)
        {
            return;
        }

        __state.ours = true;
        __state.mirrored = HypnotizedZomboss.MirrorEffects;
        HypnotizedZomboss.MirrorEffects = true;
    }

    public static Exception Finalizer(Exception __exception, HypnotizedEffectsState __state)
    {
        if (__state.ours)
        {
            HypnotizedZomboss.MirrorEffects = __state.mirrored;
        }

        return __exception;
    }
}

// Particles spawned by our boss' native code are placed for a boss on the right: mirror them. Effects are spawned
// on events, not per object per tick, and outside those calls this is one flag test.
[HarmonyPatch(typeof(GameplayActivity), nameof(GameplayActivity.AddTodParticle), typeof(float), typeof(float), typeof(int), typeof(ParticleEffect))]
public class GameplayActivity_AddTodParticle_HypnotizedBoss_Patch
{
    public static void Prefix(ref float theX)
    {
        if (HypnotizedZomboss.MirrorEffects)
        {
            theX = HypnotizedZomboss.MirrorSum - theX;
        }
    }
}

[HarmonyPatch(typeof(Zombie), nameof(Zombie.SquishAllInSquare))]
public class Zombie_SquishAllInSquare_BossBall_Patch
{
    // Our own boss' ball: the enemy zombies of the tile, and no plants.
    public static bool Prefix(Zombie __instance, int theX, int theY)
    {
        if (HypnotizedBossBall.ActiveHypnotized == IntPtr.Zero || __instance == null || __instance.Pointer != HypnotizedBossBall.ActiveHypnotized)
        {
            return true;
        }

        try
        {
            // theX is the column of the native ball; ours is seen (and kills) in the mirrored one.
            HypnotizedBossBall.KillInTile(__instance, 8 - theX, theY, false);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Hypnotized Zomboss' ball failed: {e.Message}");
        }

        return false;
    }

    public static void Postfix(Zombie __instance, int theX, int theY)
    {
        if (HypnotizedBossBall.Active == IntPtr.Zero || __instance == null || __instance.Pointer != HypnotizedBossBall.Active)
        {
            return;
        }

        try
        {
            HypnotizedBossBall.KillInTile(__instance, theX, theY, true);
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Boss ball vs hypnotized zombies failed: {e.Message}");
        }
    }
}

// Our own boss' ball rolls over our mowers without setting them off (only UpdateBossFireball and a Gargantuar
// squish a mower, and the flag is only up during the former).
[HarmonyPatch(typeof(LawnMower), nameof(LawnMower.SquishMower))]
public class LawnMower_SquishMower_HypnotizedBoss_Patch
{
    public static bool Prefix()
    {
        return HypnotizedBossBall.ActiveHypnotized == IntPtr.Zero;
    }
}
