using System;
using System.Collections.Generic;
using System.Drawing;
using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;
using CombatAgent.Features.Dodge;
using Graphics = ExileCore2.Graphics;

namespace CombatAgent.Features.Targeting
{
    // Settings > Targeting > Cursor Area: while the fight key is held, only monsters around the spot
    // the player points at are attacked.
    //
    // The agent moves the cursor itself to aim, so the spot cannot simply be the cursor. It is kept
    // apart: every movement of the player's own hand moves the spot by the same amount, while the
    // cursor moves the agent makes (reported through AgentMoved) do not move it.
    public static class CursorArea
    {
        private static Vector2 _spot, _last;
        private static bool _held;

        private static Settings.TargetingSettings Targeting => CombatAgent.Instance?.Settings?.Targeting;
        public static bool On => Targeting?.CursorArea?.Value == true;
        public static float Radius => Targeting?.CursorAreaRadius?.Value ?? 40;

        // The spot on the screen.
        public static Vector2 Spot => _spot;

        // Once a tick, before the routine runs. Not held: the spot is the cursor.
        public static void Update(GameController gc, bool active)
        {
            var mouse = ExileCore2.Input.MousePosition;
            // Judged by the last tick: on the tick the key is let go the spot is still needed, to put
            // the cursor back where the player points.
            _spot = _held ? _spot + (mouse - _last) : mouse;
            _spot = Clamp(gc, _spot);
            _last = mouse;
            _held = active;
        }

        // Every cursor move the agent makes, so it is not taken for the player's hand.
        // Called from a pool thread by the human-like mouse too.
        public static void AgentMoved(Vector2 pos) => _last = pos;

        private static Vector2 Clamp(GameController gc, Vector2 p)
        {
            try
            {
                var w = gc.Window.GetWindowRectangleTimeCache;
                return new Vector2(Math.Clamp(p.X, 0f, w.Width), Math.Clamp(p.Y, 0f, w.Height));
            }
            catch { return p; }
        }

        // The spot on the ground (grid). The camera is tilted, so this is solved in a few small steps
        // from the character's position instead of in one.
        public static bool TryGrid(GameController gc, out Vector2 grid)
        {
            grid = default;
            var player = gc?.Player;
            if (player == null) return false;
            var g = player.GridPos;
            for (int i = 0; i < 6; i++)
            {
                var s0 = DangerAvoider.ToScreen(gc, g, player);
                var sx = DangerAvoider.ToScreen(gc, g + new Vector2(4, 0), player);
                var sy = DangerAvoider.ToScreen(gc, g + new Vector2(0, 4), player);
                if (s0 == Vector2.Zero || sx == Vector2.Zero || sy == Vector2.Zero) return false;
                var a = (sx - s0) / 4f;
                var b = (sy - s0) / 4f;
                float det = a.X * b.Y - a.Y * b.X;
                if (MathF.Abs(det) < 1e-4f) return false;
                var d = _spot - s0;
                var step = new Vector2((d.X * b.Y - d.Y * b.X) / det, (a.X * d.Y - a.Y * d.X) / det);
                g += step;
                if (step.LengthSquared() < 0.25f) break;
            }
            grid = g;
            return true;
        }

        public static bool Keeps(Entity e, Vector2 center, Vector2 player)
        {
            try
            {
                // Only the area counts, whatever the rarity.
                float r = Radius;
                return Vector2.DistanceSquared(center, e.GridPos) <= r * r;
            }
            catch { return false; }
        }

        // Settings > Targeting > Show Cursor Area. Brighter while the fight key is held.
        public static void Draw(Graphics g, GameController gc)
        {
            try
            {
                var t = Targeting;
                if (t?.CursorArea?.Value != true || t.ShowCursorArea?.Value != true) return;
                if (gc?.InGame != true || gc.Player == null || !TryGrid(gc, out var center)) return;
                var cam = gc.IngameState.Camera;
                float z = gc.Player.Pos.Z, r = Radius;
                var color = Color.FromArgb(_held ? 220 : 90, Color.Cyan);
                const int N = 48;
                Vector2 prev = Vector2.Zero;
                for (int i = 0; i <= N; i++)
                {
                    float a = i * MathF.PI * 2f / N;
                    var p = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
                    var s = cam.WorldToScreen(new Vector3(p.GridToWorld(), z));
                    if (i > 0 && prev != Vector2.Zero && s != Vector2.Zero) g.DrawLine(prev, s, 2f, color);
                    prev = s;
                }
            }
            catch { }
        }
    }
}
