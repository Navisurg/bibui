using Bibui.Stdlib;
using Bibui.Core;
using Bibui.Platform.Wayland;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Raster.Skia;

namespace Bibui.WaylandTests;

/// <summary>
/// The host's logic without a compositor: the node arena, the configure
/// handshake as state, and the host's contract before it is opened. What the
/// window presents with, EGL and GL, is tested in <see cref="EglTests"/>.
/// </summary>
internal static unsafe class HostTests
{
    public static void Register(Harness t)
    {
        // ── When a frame is drawn ────────────────────────────────────────────

        t.Run("frames: the screen asks once every swap is answered, or while a configure waits", () =>
        {
            static bool Ready(uint swap, uint done, bool configureToAck) =>
                FramePacing.Ready(new FramePacing { SwapGen = swap, FrameDoneGen = done }, configureToAck);
            Assert.True(Ready(4, 4, false), "every swap answered");
            Assert.True(!Ready(5, 4, false), "a swap unanswered (hidden): not asked");
            Assert.True(Ready(0, 0, true), "the first frame, after the first configure");
            Assert.True(Ready(9, 8, true), "a new size is acked at once, answered or not");
            Assert.True(Ready(uint.MaxValue, uint.MaxValue, false), "generations compare across wrap-around");
        });

        t.Run("frames: a swap counts only when it succeeded and asked for its callback", () =>
        {
            var p = default(FramePacing);
            FramePacing.AfterSwap(ref p, succeeded: false);
            Assert.Eq((0u, 0u), (p.SwapGen, p.FrameDoneGen), "a failed swap counts nothing");
            Assert.True(FramePacing.Ready(p, false), "so the window is still ready, and throws the error instead of waiting");
            FramePacing.AfterSwap(ref p, succeeded: true);
            Assert.Eq((1u, 0u), (p.SwapGen, p.FrameDoneGen), "a swap that showed a frame: one callback pending");
            Assert.True(!FramePacing.Ready(p, false), "not ready until it is answered");
            FramePacing.Answered(ref p);
            Assert.True(FramePacing.Ready(p, false), "answered: ready");
        });

        t.Run("frames: a pending callback the window drops counts as answered; done never passes swap", () =>
        {
            // Swap's steps over the generations, through every sequence of
            // swaps (ok or failed), answers and configures, as the window runs
            // them: drop what is pending before a swap, count the swap if it
            // succeeded; answer only what is pending.
            var rng = new Random(141);
            var p = default(FramePacing);
            int drops = 0;
            for (int step = 0; step < 10_000; step++)
            {
                switch (rng.Next(4))
                {
                    case 0: // Swap, ready or for a configure
                    case 1:
                        if (FramePacing.Pending(p)) { FramePacing.Answered(ref p); drops++; }
                        FramePacing.AfterSwap(ref p, succeeded: rng.Next(10) != 0);
                        break;
                    case 2: // the compositor answers, if anything is pending
                        if (FramePacing.Pending(p)) FramePacing.Answered(ref p);
                        break;
                    case 3: // Dispose's drop, without disposing
                        if (FramePacing.Pending(p)) { FramePacing.Answered(ref p); drops++; }
                        break;
                }
                uint behind = p.SwapGen - p.FrameDoneGen;
                Assert.True(behind <= 1, $"at most one callback pending, and done never passes swap (step {step}: swap {p.SwapGen}, done {p.FrameDoneGen})");
            }
            Assert.True(drops > 0, "drops happened");
            // A dropped callback leaves the window ready at once.
            var q = default(FramePacing);
            FramePacing.AfterSwap(ref q, succeeded: true);
            FramePacing.Answered(ref q); // dropped
            Assert.True(FramePacing.Ready(q, false), "nothing waits for a dropped callback");
        });

        // ── The node arena ───────────────────────────────────────────────────

        t.Run("node arena: nodes are pushed one after another after the nil node, and a freed node is reused, zeroed", () =>
        {
            var nodes = Arena.Create(16 << 20);
            try
            {
                nodes.Push<WaylandUserData>(1); // slot 0: the nil node, as the window pushes it
                var s = new ScaleState();
                int one = ScaleState.AddOutput(ref s, nodes, 0, 1), two = ScaleState.AddOutput(ref s, nodes, 0, 2);
                Assert.True(one == 1 && two == 2 && WaylandUserData.Nodes(nodes).Length == 3, "contiguous after the nil node");
                WaylandUserData.Nodes(nodes)[one].Scale = 2;
                ScaleState.OnOutputGone(ref s, WaylandUserData.Nodes(nodes), one);
                int again = ScaleState.AddOutput(ref s, nodes, 0, 3);
                Assert.True(again == one && WaylandUserData.Nodes(nodes)[again].Scale == 0 && WaylandUserData.Nodes(nodes).Length == 3,
                    "reused from the free list, zeroed; the arena did not grow");
                for (int i = 0; i < 10_000; i++) ScaleState.AddOutput(ref s, nodes, 0, (uint)(10 + i));
                Assert.Eq(10_003, WaylandUserData.Nodes(nodes).Length, "grows past any size given up front");
            }
            finally { nodes.Release(); }
        });

        // ── Configure handshake ──────────────────────────────────────────────

        t.Run("configure: nothing is pending until xdg_surface.configure completes the sequence", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(800, 600, []);
            Assert.True(!c.HasPending && !c.EverConfigured, "toplevel.configure alone");
            c.OnSurfaceConfigure(7);
            Assert.True(c.HasPending && c.EverConfigured, "completed");
            var r = c.Take(100, 100, 10, 10);
            Assert.Eq(new ResolvedConfigure(800, 600, 7, ToplevelStates.None), r);
            Assert.True(!c.HasPending, "taken");
        });

        t.Run("configure: zero means keep the current size", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(0, 0, []);
            c.OnSurfaceConfigure(1);
            var r = c.Take(720, 420, 10, 10);
            Assert.Eq((720, 420), (r.Width, r.Height), "kept");
            c.OnToplevelConfigure(0, 300, []);
            c.OnSurfaceConfigure(2);
            r = c.Take(720, 420, 10, 10);
            Assert.Eq((720, 300), (r.Width, r.Height), "one axis");
        });

        t.Run("configure: the minimum size holds whatever the compositor asks", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(100, 50, []);
            c.OnSurfaceConfigure(3);
            var r = c.Take(720, 420, 240, 160);
            Assert.Eq((240, 160), (r.Width, r.Height), "clamped");
        });

        t.Run("configure: only the latest of several sequences is acked", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(500, 400, []);
            c.OnSurfaceConfigure(10);
            c.OnToplevelConfigure(900, 700, []);
            c.OnSurfaceConfigure(11);
            var r = c.Take(1, 1, 1, 1);
            Assert.Eq(11u, r.Serial, "latest serial");
            Assert.Eq((900, 700), (r.Width, r.Height), "latest size");
            Assert.Throws<InvalidOperationException>(() => c.Take(1, 1, 1, 1));
        });

        t.Run("configure: states arrive as an array and become flags", () =>
        {
            var c = new ToplevelConfigure();
            c.OnToplevelConfigure(10, 10, [(uint)XdgToplevel.State.Activated, (uint)XdgToplevel.State.Resizing, 99]);
            c.OnSurfaceConfigure(1);
            Assert.Eq(ToplevelStates.Activated | ToplevelStates.Resizing, c.Take(1, 1, 1, 1).States, "states");
        });

        // ── The host before it is opened ─────────────────────────────────────

        t.Run("window: closed and inert until opened; Wake is a no-op", () =>
        {
            var host = new WaylandWindow();
            Assert.True(host.IsClosing, "closing before open");
            Assert.Eq(1f, host.Scale, "scale");
            Assert.Eq(KeyModifiers.None, host.HeldModifiers, "modifiers");
            Assert.Eq("", host.GetClipboardText(), "no clipboard: empty, not null");
            host.SetClipboardText("x");
            host.SetCursor(CursorShape.Text);
            host.Wake();
            // Its OS layer is bound to those same methods, and as inert.
            Assert.True(host.OS.GetClipboardText is not null && host.OS.SetClipboardText is not null
                && host.OS.SetCursor is not null && host.OS.Wake is not null, "every hook bound");
            Assert.Eq("x", host.OS.GetClipboardText!(), "the hook reads the same clipboard the method wrote");
            host.OS.SetClipboardText!("x");
            host.OS.SetCursor!(CursorShape.Text);
            host.OS.Wake!();
            var events = host.GetEvents(wait: true);
            Assert.Eq(0, events.Count, "GetEvents on a closed window returns nothing at once");
            Assert.Eq(0, host.GetEvents(wait: false).Count, "and without waiting: no wait for a frame callback that cannot come");
            // No EGL until it opens: drawing and swapping do nothing, and the target has no loader.
            WaylandWindow.BeginDraw(host);
            host.Swap();
            Assert.True(host.Gl.GetProcAddress == 0 && host.Gl.Width == 0, "no GL target before open");
            host.Dispose(); // copes with never having opened
        });
    }
}
