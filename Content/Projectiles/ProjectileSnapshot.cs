using Il2CppReloaded.Gameplay;
using UnityEngine;

namespace PvZReCoreLib.Content.Projectiles;

// One shared, per-frame look at every live shot on the board, for plants that act on shots passing over them (a Torchwood-like
// plant setting peas alight). Same reason as ZombieSnapshot: reading a projectile costs several native calls, so the board is
// walked once per frame however many plants ask, and nothing is walked at all while no plant asks.
//
// The snapshot is only as fresh as the frame it was taken in: a shot may have died or been converted since (re-check mDead).
public static class ProjectileSnapshot
{
    public struct Entry
    {
        public Projectile Projectile;
        public ProjectileType Type;
        public int Row;
        public float X;
    }

    private static readonly List<Entry> entries = new List<Entry>();
    private static int frame = -1;
    private static IntPtr boardPointer = IntPtr.Zero;

    // Do not change the returned list; do not keep it past the current update.
    public static List<Entry> Get(Board board)
    {
        if (board == null)
        {
            entries.Clear();
            return entries;
        }

        int currentFrame = Time.frameCount;
        if (frame == currentFrame && boardPointer == board.Pointer)
        {
            return entries;
        }

        frame = currentFrame;
        boardPointer = board.Pointer;
        entries.Clear();

        var list = board.m_projectiles?.m_list;
        if (list == null)
        {
            return entries;
        }

        foreach (var item in list)
        {
            var projectile = item?.mItem;
            if (projectile == null || projectile.mDead)
            {
                continue;
            }

            entries.Add(new Entry
            {
                Projectile = projectile,
                Type = projectile.mProjectileType,
                Row = projectile.mRow,
                X = projectile.mPosX,
            });
        }

        return entries;
    }
}
