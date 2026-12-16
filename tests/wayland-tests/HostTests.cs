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
        // ── When a frame is shown ────────────────────────────────────────────

        t.Run("frames: a frame that waits is swapped once the last swap is answered, or for a configure; nothing else is", () =>
        {
            Assert.Eq(PresentStep.Show, WaylandWindow.PresentStepFor(5, 4, 4, configureToAck: false, closing: false), "drawn, every swap answered: shown at once, or on the ask without a build");
            Assert.Eq(PresentStep.Skip, WaylandWindow.PresentStepFor(5, 4, 3, configureToAck: false, closing: false), "drawn before the last swap is answered: it waits for the ask");
            Assert.Eq(PresentStep.Skip, WaylandWindow.PresentStepFor(4, 4, 4, configureToAck: false, closing: false), "nothing drawn waits: the ask swaps nothing");
            Assert.Eq(PresentStep.Show, WaylandWindow.PresentStepFor(1, 0, 0, configureToAck: true, closing: false), "the first frame, after the first configure");
            Assert.Eq(PresentStep.Show, WaylandWindow.PresentStepFor(5, 4, 3, configureToAck: true, closing: false), "a new size is shown at once, answered or not");
            Assert.Eq(PresentStep.Skip, WaylandWindow.PresentStepFor(5, 4, 4, configureToAck: false, closing: true), "closing: drawn, not shown");
            Assert.Eq(PresentStep.Skip, WaylandWindow.PresentStepFor(5, 4, 3, configureToAck: true, closing: true), "closing, with a configure to ack");
            Assert.Eq(PresentStep.Show, WaylandWindow.PresentStepFor(0, uint.MaxValue, uint.MaxValue, configureToAck: false, closing: false), "generations compare across wrap-around");
        });

        t.Run("frames: a hidden window's frames wait as one; the ask shows it without a build, then the next may be built", () =>
        {
            // Present's and the ask's steps over the generations, as the window
            // runs them. One frame shown, then hidden: its callback does not come.
            var p = default(FramePacing);
            FramePacing.Drawn(ref p);
            FramePacing.AfterSwap(ref p, succeeded: true);
            int swaps = 0;
            for (int frame = 0; frame < 50; frame++)
            {
                FramePacing.Drawn(ref p);
                if (WaylandWindow.PresentStepFor(p.ProducedGen, p.SwapGen, p.ShownGen, false, false) == PresentStep.Skip) continue;
                swaps++;
                FramePacing.AfterSwap(ref p, succeeded: true);
            }
            Assert.Eq(0, swaps, "50 frames built while hidden (outside reasons), none swapped");
            Assert.Eq((2u, 1u, 0u), (p.ProducedGen, p.SwapGen, p.ShownGen), "one frame waits, the last drawn");
            Assert.True(FramePacing.FrameWaits(p), "so a frame the build asks for (an animation) waits");
            FramePacing.Answered(ref p); // shown again: the callback comes, the compositor's ask
            Assert.Eq(PresentStep.Show, WaylandWindow.PresentStepFor(p.ProducedGen, p.SwapGen, p.ShownGen, false, false), "the ask swaps the frame that waits, with no build");
            FramePacing.AfterSwap(ref p, succeeded: true);
            Assert.True(FramePacing.FrameWaits(p), "swapped, not yet answered: the animation still waits");
            FramePacing.Answered(ref p);
            Assert.True(!FramePacing.FrameWaits(p), "answered: the compositor has used the last one, and the animation's next frame is built");
            Assert.Eq(PresentStep.Skip, WaylandWindow.PresentStepFor(p.ProducedGen, p.SwapGen, p.ShownGen, false, false), "and the ask swaps nothing itself");
        });

        t.Run("frames: a swap counts only when it succeeded and asked for its callback", () =>
        {
            var p = default(FramePacing);
            FramePacing.Drawn(ref p);
            FramePacing.AfterSwap(ref p, succeeded: false);
            Assert.Eq((1u, 0u, 0u), (p.ProducedGen, p.SwapGen, p.ShownGen), "a failed swap counts nothing");
            Assert.Eq(PresentStep.Show, WaylandWindow.PresentStepFor(p.ProducedGen, p.SwapGen, p.ShownGen, false, false), "so the frame still waits to be shown, and GetEvents throws the error");
            FramePacing.AfterSwap(ref p, succeeded: true);
            Assert.Eq((1u, 1u, 0u), (p.ProducedGen, p.SwapGen, p.ShownGen), "a swap that showed a frame: one callback pending");
            FramePacing.Drawn(ref p);
            Assert.Eq(PresentStep.Skip, WaylandWindow.PresentStepFor(p.ProducedGen, p.SwapGen, p.ShownGen, false, false), "a frame drawn before it is answered waits");
            FramePacing.Answered(ref p);
            Assert.Eq(PresentStep.Show, WaylandWindow.PresentStepFor(p.ProducedGen, p.SwapGen, p.ShownGen, false, false), "answered: shown");
        });

        t.Run("frames: a pending callback the window drops counts as answered; each generation is at most one ahead of the next", () =>
        {
            // Present's and the ask's steps over the generations, through every
            // sequence of draws, swaps (ok or failed), answers and configures,
            // as the window runs them.
            var rng = new Random(141);
            var p = default(FramePacing);
            int drops = 0;
            for (int step = 0; step < 10_000; step++)
            {
                switch (rng.Next(4))
                {
                    case 0: // Present for a configure: drop what is pending, swap
                        FramePacing.Drawn(ref p);
                        if (FramePacing.Pending(p)) { FramePacing.Answered(ref p); drops++; }
                        FramePacing.AfterSwap(ref p, succeeded: rng.Next(10) != 0);
                        break;
                    case 1: // Present
                        FramePacing.Drawn(ref p);
                        if (WaylandWindow.PresentStepFor(p.ProducedGen, p.SwapGen, p.ShownGen, false, false) == PresentStep.Show)
                            FramePacing.AfterSwap(ref p, succeeded: rng.Next(10) != 0);
                        break;
                    case 2: // the compositor answers, if anything is pending; the ask
                        if (FramePacing.Pending(p)) FramePacing.Answered(ref p);
                        if (WaylandWindow.PresentStepFor(p.ProducedGen, p.SwapGen, p.ShownGen, false, false) == PresentStep.Show)
                            FramePacing.AfterSwap(ref p, succeeded: rng.Next(10) != 0);
                        break;
                    case 3: // Dispose's drop, without disposing
                        if (FramePacing.Pending(p)) { FramePacing.Answered(ref p); drops++; }
                        break;
                }
                Assert.True(p.ProducedGen - p.SwapGen <= 1 && p.SwapGen - p.ShownGen <= 1,
                    $"each at most one ahead (step {step}: produced {p.ProducedGen}, swap {p.SwapGen}, shown {p.ShownGen})");
            }
            Assert.True(drops > 0, "drops happened");
            // A dropped callback leaves nothing waiting.
            var q = default(FramePacing);
            FramePacing.Drawn(ref q);
            FramePacing.AfterSwap(ref q, succeeded: true);
            FramePacing.Answered(ref q); // dropped
            Assert.True(!FramePacing.FrameWaits(q), "nothing waits for a dropped callback");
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
            // No EGL until it opens: drawing brackets do nothing, and the target has no loader.
            WaylandWindow.BeginDraw(host);
            WaylandWindow.EndDraw(host);
            Assert.True(host.Gl.GetProcAddress == 0 && host.Gl.Width == 0, "no GL target before open");
            host.Dispose(); // copes with never having opened
        });
    }
}
