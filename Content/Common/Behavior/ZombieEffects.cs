using System.Collections.Generic;
using HarmonyLib;
using Il2CppReloaded.Gameplay;

namespace PvZReCoreLib.Content.Common.Behavior;

// ZombieEffects - the ONE shared per-tick step for timed things that happen to a zombie (knockback, tosses, warps, lane lures,
// stuns, "sun owed" marks...). It exists because every Harmony postfix on Zombie.Update is an IL2CPP -> managed transition for
// every zombie on every tick, even when it returns at once: eight separate postfixes (one per feature) made the game visibly
// slower. Features no longer patch Zombie.Update and no longer keep their own Dictionary<Zombie, State>; they derive from
// ZombieEffect, bring their own logic and Attach() an instance to the zombie.
//
//   public sealed class MyEffect : ZombieEffect
//   {
//       public override void OnTick(Zombie zombie) { ...once per game tick...; if (finished) Done = true; }
//   }
//   ZombieEffects.Attach(zombie, new MyEffect());                        // Replace an effect of the same type already on the zombie
//   ZombieEffects.Attach(zombie, new MyEffect(), ZombieEffectAttach.KeepExisting);   // ... or keep it and refuse the new one
//   ZombieEffects.Has<MyEffect>(zombie), TryGet<MyEffect>(zombie, out var e), Cancel<MyEffect>(zombie), IsBlocked(zombie)
//
// Why a tick-driven effect and not a component on the zombie's GameObject: the game runs its simulation in Board.UpdateGame
// (about 100 ticks a second, scaled by the game speed), not in Unity's Update, so a MonoBehaviour would run at the frame rate
// and ignore the game speed; and the game's own Zombie.Update overwrites the position every tick, so effects that move a
// zombie have to write it again right AFTER that call, which is what this postfix is.
//
// Cost model
//  * Nothing active: the postfix is one Count read (plus the ambient handlers, see RegisterAmbient - at the moment one cheap
//    check for the hypnotized-dancer pin). No allocation, no native call.
//  * Something active (some zombie has an effect): every zombie ticking pays one dictionary lookup by native pointer; only a
//    zombie that actually has effects runs any effect code. No allocation per tick (index loops, no LINQ, no delegates).
//
// Storage: one dictionary inside this class, keyed by the zombie's native pointer (stable and cheap to hash; zombie objects are
// pooled by the game's DataArray, so the pointer alone could be reused by a later zombie - see the cleanup below). The entry
// holds the managed wrapper, which also keeps the native object from being freed and its address reused while the entry lives.
// There is no cheaper home for rich state: the game's own Zombie fields are fixed-layout and saved (no room for a managed
// object, and a hack there would corrupt save files), and Il2CppInterop cannot add fields to a game class.
//
// Cleanup (an entry can never leak or leak onto another zombie):
//  * a zombie that dies: effects with EndsOnDeath (the default) are ended with OnEnd(zombie, died: true) on the first tick
//    it is dead; the ones that carry on through the death animation (EndsOnDeath = false) end themselves when done;
//  * a pooled zombie object that is re-initialised (Zombie.ZombieInitialize) for a new zombie: whatever was still attached is
//    discarded (OnDiscard) before the new zombie's first tick;
//  * the board is torn down or a level starts (Board.DisposeBoard / Board.InitLevel): everything is discarded.
public enum ZombieEffectAttach
{
    // An effect of the same type already on the zombie is discarded (OnDiscard) and the new one takes over.
    Replace,

    // An effect of the same type already on the zombie stays; the new one is refused (Attach returns false).
    KeepExisting,

    // Always added next to the others (an effect type that stacks).
    Stack,
}

public abstract class ZombieEffect
{
    // The zombie this effect is attached to (set by Attach).
    public Zombie Zombie { get; internal set; }

    // Set to true (from OnTick or OnAttach) when the effect has finished; the platform then calls OnEnd(zombie, false) and drops it.
    public bool Done { get; protected set; }

    // true: the effect moves/holds the zombie (it writes mPosX / mPosY each tick). Features that would fight over the position
    // can ask ZombieEffects.IsBlocked(zombie) before starting.
    public virtual bool IsBlocking => false;

    // A free-form tag, for ZombieEffects.HasKind(zombie, kind) ("mover", "stun", ...), when a type test is too narrow.
    public virtual string Kind => null;

    // true (default): the effect is ended by the platform as soon as the zombie is dead or dying (OnEnd(zombie, died: true)) and
    // OnTick is not called for a dying zombie. false: the effect keeps ticking through the death animation and decides itself.
    public virtual bool EndsOnDeath => true;

    // The effect was just attached.
    public virtual void OnAttach(Zombie zombie)
    {
    }

    // Once per game tick for this zombie, right after the game's own Zombie.Update. Set Done = true to finish.
    public abstract void OnTick(Zombie zombie);

    // The effect ended: Done was set (died = false) or the zombie died while EndsOnDeath is true (died = true).
    public virtual void OnEnd(Zombie zombie, bool died)
    {
    }

    // The effect was removed without finishing: cancelled, replaced by a new one of its type, or the zombie object was reused / the
    // board was torn down. Do not touch the zombie here (it may be gone); only release what the effect itself holds.
    public virtual void OnDiscard()
    {
    }

    internal bool Ended;
}

public static class ZombieEffects
{
    private sealed class Entry
    {
        public Zombie Zombie;
        public readonly List<ZombieEffect> Effects = new List<ZombieEffect>(2);

        // > 0 while this zombie's effects are being ticked: removal from the list is then deferred to the end of the tick.
        public int Depth;
        public bool Dirty;
    }

    private static readonly Dictionary<IntPtr, Entry> entries = new Dictionary<IntPtr, Entry>();

    // Always-on per-zombie handlers (copy-on-write array: no allocation, no lock per tick). Only for a cheap check that has to
    // look at every zombie because nothing marks the zombies it applies to (see RegisterAmbient).
    private static Action<Zombie>[] ambient = Array.Empty<Action<Zombie>>();

    // Number of zombies that currently have at least one effect.
    public static int ActiveZombies => entries.Count;

    #region Attach / query / cancel

    // Attaches the effect to the zombie. Returns false when it was refused (KeepExisting and one of that type is already there).
    public static bool Attach(Zombie zombie, ZombieEffect effect, ZombieEffectAttach mode = ZombieEffectAttach.Replace)
    {
        if (zombie == null || effect == null)
        {
            return false;
        }

        var pointer = zombie.Pointer;
        if (!entries.TryGetValue(pointer, out var entry))
        {
            entry = new Entry { Zombie = zombie };
        }

        if (mode != ZombieEffectAttach.Stack)
        {
            var type = effect.GetType();
            for (int i = 0; i < entry.Effects.Count; i++)
            {
                var existing = entry.Effects[i];
                if (existing.Ended || existing.GetType() != type)
                {
                    continue;
                }

                if (mode == ZombieEffectAttach.KeepExisting)
                {
                    return false;
                }

                Discard(entry, existing);
            }

            Settle(entry);
        }

        // (Settling may have dropped the entry from the table when the discarded effect was its only one.)
        entries[pointer] = entry;
        effect.Zombie = zombie;
        effect.Ended = false;
        entry.Effects.Add(effect);

        try
        {
            effect.OnAttach(zombie);
        }
        catch (Exception e)
        {
            MelonLoader.MelonLogger.Error($"[ZombieEffects] {effect.GetType().Name}.OnAttach threw, effect dropped: {e}");
            Discard(entry, effect);
            Settle(entry);
        }

        return true;
    }

    public static bool Has<T>(Zombie zombie) where T : ZombieEffect
    {
        return TryGet<T>(zombie, out _);
    }

    public static bool TryGet<T>(Zombie zombie, out T effect) where T : ZombieEffect
    {
        effect = null;
        if (entries.Count == 0 || zombie == null || !entries.TryGetValue(zombie.Pointer, out var entry))
        {
            return false;
        }

        for (int i = 0; i < entry.Effects.Count; i++)
        {
            if (!entry.Effects[i].Ended && entry.Effects[i] is T typed)
            {
                effect = typed;
                return true;
            }
        }

        return false;
    }

    // true when any effect on the zombie says IsBlocking (it is moving or holding the zombie).
    public static bool IsBlocked(Zombie zombie)
    {
        if (entries.Count == 0 || zombie == null || !entries.TryGetValue(zombie.Pointer, out var entry))
        {
            return false;
        }

        for (int i = 0; i < entry.Effects.Count; i++)
        {
            if (!entry.Effects[i].Ended && entry.Effects[i].IsBlocking)
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasKind(Zombie zombie, string kind)
    {
        if (entries.Count == 0 || zombie == null || kind == null || !entries.TryGetValue(zombie.Pointer, out var entry))
        {
            return false;
        }

        for (int i = 0; i < entry.Effects.Count; i++)
        {
            if (!entry.Effects[i].Ended && entry.Effects[i].Kind == kind)
            {
                return true;
            }
        }

        return false;
    }

    // Removes every effect of type T from the zombie without finishing it (OnDiscard). Returns whether there was one.
    public static bool Cancel<T>(Zombie zombie) where T : ZombieEffect
    {
        if (entries.Count == 0 || zombie == null || !entries.TryGetValue(zombie.Pointer, out var entry))
        {
            return false;
        }

        bool any = false;
        for (int i = 0; i < entry.Effects.Count; i++)
        {
            var effect = entry.Effects[i];
            if (!effect.Ended && effect is T)
            {
                Discard(entry, effect);
                any = true;
            }
        }

        Settle(entry);
        return any;
    }

    public static void CancelAll(Zombie zombie)
    {
        if (entries.Count == 0 || zombie == null || !entries.TryGetValue(zombie.Pointer, out var entry))
        {
            return;
        }

        for (int i = 0; i < entry.Effects.Count; i++)
        {
            var effect = entry.Effects[i];
            if (!effect.Ended)
            {
                Discard(entry, effect);
            }
        }

        Settle(entry);
    }

    #endregion

    #region Ambient handlers

    // The exception to "nothing happens unless an effect is attached": a handler that runs for EVERY zombie on every tick, for a
    // check that has to look at all zombies because nothing marks the ones it applies to (the hypnotized-dancer pin: "a
    // mind-controlled dancer in its walk-in phase"). It saves its own Zombie.Update patch, but costs a call per zombie per tick,
    // so it must start with an O(1) early-out. Prefer Attach() whenever the feature knows which zombie it acts on.
    public static void RegisterAmbient(Action<Zombie> tick)
    {
        if (tick == null)
        {
            return;
        }

        foreach (var existing in ambient)
        {
            if (existing == tick)
            {
                return;
            }
        }

        var copy = new Action<Zombie>[ambient.Length + 1];
        Array.Copy(ambient, copy, ambient.Length);
        copy[copy.Length - 1] = tick;
        ambient = copy;
    }

    #endregion

    #region Internals

    // Ends an effect without finishing it (OnDiscard). Marks it only: callers loop over the list, so the slot is released by Settle afterwards.
    private static void Discard(Entry entry, ZombieEffect effect)
    {
        effect.Ended = true;
        try
        {
            effect.OnDiscard();
        }
        catch (Exception e)
        {
            MelonLoader.MelonLogger.Error($"[ZombieEffects] {effect.GetType().Name}.OnDiscard threw: {e}");
        }

        entry.Dirty = true;
    }

    // Releases the ended effects' list slots now, unless the entry is in the middle of its tick (then the tick does it at its end).
    private static void Settle(Entry entry)
    {
        if (entry.Depth == 0 && entry.Dirty)
        {
            Compact(entry);
        }
    }

    // Drops the ended effects of an entry that is not being ticked, and the entry itself when nothing is left.
    private static void Compact(Entry entry)
    {
        var effects = entry.Effects;
        int write = 0;
        for (int read = 0; read < effects.Count; read++)
        {
            if (!effects[read].Ended)
            {
                effects[write++] = effects[read];
            }
        }

        if (write < effects.Count)
        {
            effects.RemoveRange(write, effects.Count - write);
        }

        entry.Dirty = false;

        if (effects.Count == 0)
        {
            entries.Remove(entry.Zombie.Pointer);
        }
    }

    // The postfix body: ambient handlers, then the zombie's own effects.
    internal static void Tick(Zombie zombie)
    {
        var handlers = ambient;
        for (int i = 0; i < handlers.Length; i++)
        {
            handlers[i](zombie);
        }

        if (entries.Count == 0 || !entries.TryGetValue(zombie.Pointer, out var entry))
        {
            return;
        }

        entry.Depth++;
        int count = entry.Effects.Count;
        bool deathKnown = false;
        bool dying = false;

        for (int i = 0; i < count; i++)
        {
            var effect = entry.Effects[i];
            if (effect.Ended)
            {
                continue;
            }

            try
            {
                if (effect.EndsOnDeath)
                {
                    if (!deathKnown)
                    {
                        dying = zombie.IsDeadOrDying();
                        deathKnown = true;
                    }

                    if (dying)
                    {
                        effect.Ended = true;
                        entry.Dirty = true;
                        effect.OnEnd(zombie, true);
                        continue;
                    }
                }

                effect.OnTick(zombie);

                if (effect.Done && !effect.Ended)
                {
                    effect.Ended = true;
                    entry.Dirty = true;
                    effect.OnEnd(zombie, false);
                }
            }
            catch (Exception e)
            {
                // A faulty effect must neither spam the log every tick nor stop the other effects: it is dropped.
                MelonLoader.MelonLogger.Error($"[ZombieEffects] {effect.GetType().Name} threw, effect dropped: {e}");
                if (!effect.Ended)
                {
                    effect.Ended = true;
                    entry.Dirty = true;
                    try
                    {
                        effect.OnDiscard();
                    }
                    catch
                    {
                        // already reported above; nothing more to do
                    }
                }
            }
        }

        entry.Depth--;
        Settle(entry);
    }

    // The game re-initialised this zombie object for a new zombie (DataArray pooling): nothing attached to its previous life survives.
    internal static void OnZombieInitialized(Zombie zombie)
    {
        if (entries.Count == 0 || zombie == null || !entries.TryGetValue(zombie.Pointer, out var entry))
        {
            return;
        }

        for (int i = 0; i < entry.Effects.Count; i++)
        {
            var effect = entry.Effects[i];
            if (!effect.Ended)
            {
                Discard(entry, effect);
            }
        }

        Settle(entry);
    }

    // Board torn down / level started: no effect outlives its board.
    internal static void Clear()
    {
        if (entries.Count == 0)
        {
            return;
        }

        var all = new List<Entry>(entries.Values);
        entries.Clear();
        foreach (var entry in all)
        {
            foreach (var effect in entry.Effects)
            {
                if (effect.Ended)
                {
                    continue;
                }

                effect.Ended = true;
                try
                {
                    effect.OnDiscard();
                }
                catch (Exception e)
                {
                    MelonLoader.MelonLogger.Error($"[ZombieEffects] {effect.GetType().Name}.OnDiscard threw: {e}");
                }
            }

            entry.Effects.Clear();
        }
    }

    #endregion
}

// The one and only Zombie.Update postfix of the mod set (CC2 + CoreLib features all go through ZombieEffects).
[HarmonyPatch(typeof(Zombie), nameof(Zombie.Update))]
public class Zombie_Update_Effects_Patch
{
    public static void Postfix(Zombie __instance)
    {
        if (__instance == null)
        {
            return;
        }

        ZombieEffects.Tick(__instance);
    }
}

// Cold hooks (once per spawn / once per level) that keep the effect table clean; none of them is a per-tick patch.
[HarmonyPatch(typeof(Zombie), nameof(Zombie.ZombieInitialize))]
public class Zombie_ZombieInitialize_Effects_Patch
{
    public static void Prefix(Zombie __instance)
    {
        ZombieEffects.OnZombieInitialized(__instance);
    }
}

[HarmonyPatch(typeof(Board), nameof(Board.DisposeBoard))]
public class Board_DisposeBoard_Effects_Patch
{
    public static void Prefix()
    {
        ZombieEffects.Clear();
    }
}

[HarmonyPatch(typeof(Board), nameof(Board.InitLevel))]
public class Board_InitLevel_Effects_Patch
{
    public static void Prefix()
    {
        ZombieEffects.Clear();
    }
}
