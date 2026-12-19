using System.Runtime.InteropServices;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Timeline;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace Prometheus.UnitTests;

public class GpuGroupSurfaceParityTests
{
    [Theory]
    [InlineData(101, 59)]
    [InlineData(832, 468)]
    public void ExperimentalGroupPathsPreservePremultipliedPixels(int width, int height)
    {
        if (!OperatingSystem.IsWindows()) return;
        var lut = Path.GetTempFileName();
        try
        {
            File.WriteAllText(lut, "LUT_3D_SIZE 2\n0 0 0\n0.7 0.1 0.1\n0.1 0.8 0.1\n0.8 0.9 0.1\n0.1 0.1 0.7\n0.8 0.2 0.8\n0.2 0.9 0.8\n0.9 1 0.9\n");
            CompareGroupPaths(width, height, lut);
        }
        finally { File.Delete(lut); }
    }

    private static void CompareGroupPaths(int width, int height, string lut)
    {
        D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out var device, out _, out var context).CheckError();
        using (device)
        using (context)
        using (var first = MakeTexture(23))
        using (var second = MakeTexture(44))
        using (var firstResource = first.QueryInterface<IDXGIResource>())
        using (var secondResource = second.QueryInterface<IDXGIResource>())
        using (var control = new GpuGroupSurface(width, height, false, false, false, lazyGroupTextures: false))
        using (var reuse = new GpuGroupSurface(width, height, false, true, false, lazyGroupTextures: false))
        using (var neutral = new GpuGroupSurface(width, height, false, true, true, lazyGroupTextures: true))
        {
            var shape = new ShapeMask { Kind = "polygon", Points = [new(.173, .133), new(.811, .777), new(.221, .911)] };
            foreach (var surface in new[] { control, reuse, neutral })
            {
                surface.MasksForClip = (clip, _) => clip.Id.Contains("mask", StringComparison.Ordinal)
                    ? new Dictionary<int, IReadOnlyList<GpuMaskLayerFrame>>
                        { [15] = [new("shape-" + clip.Id, null, SamMaskRefinement.Neutral, "add", shape)] }
                    : new Dictionary<int, IReadOnlyList<GpuMaskLayerFrame>>();
                surface.LutPathForClip = clip => clip.Id.Contains("lut", StringComparison.Ordinal) ? lut : null;
            }
            var track = new Track { Kind = "video" };
            GpuFrameReference? Source(string id) => new(id.StartsWith("a", StringComparison.Ordinal)
                ? firstResource.SharedHandle : secondResource.SharedHandle, width, height, 0, 1, true);

            NestedRenderNode Leaf(string id, string mode, double time)
            {
                var clip = new Clip { Id = id, Visual = new ClipVisualState
                    { Opacity = .78, RotationDegrees = 3, ScaleX = .92, ScaleY = .86, BlendMode = mode } };
                KeyframeAnimation.Set(clip, "visual.opacity", 0, .15);
                KeyframeAnimation.Set(clip, "visual.opacity", 1, .97);
                return new(clip, time, new NestedRenderLayer(clip, track, time, time, [], [], [0]), []);
            }

            NestedRenderNode Group(string id, IReadOnlyList<NestedRenderNode> children, double time, string mode = "normal")
            {
                var clip = new Clip { Id = id, Visual = new ClipVisualState
                    { Opacity = .86, RotationDegrees = -2, ScaleX = .91, ScaleY = .94, BlendMode = mode } };
                if (id.Contains("fx", StringComparison.Ordinal))
                {
                    MonochromeEffect.Set(clip, true);
                    GpuFilterEffect.Add(clip, GpuFilterEffect.BlurId);
                    GpuDetailEffect.Add(clip, GpuDetailEffect.GlowId);
                }
                if (id.Contains("lut", StringComparison.Ordinal)) GpuLutEffect.Add(clip);
                return new(clip, time, null, children);
            }

            NestedRenderNode Transition(double time, string mode)
            {
                var left = Group("left-fx", [Leaf("a-left", "normal", time)], time);
                var right = Group("right-mask", [Leaf("b-right", "normal", time)], time, mode);
                var transition = new VideoTransition { Kind = VideoTransitionOperations.Dissolve,
                    LeftClipId = left.Clip.Id, RightClipId = right.Clip.Id, DurationFrames = 24 };
                var frame = new VideoTransitionFrame(new VideoTransitionWindow(transition, left.Clip, right.Clip, 30, 1, .8, 1.2),
                    time, 1 - time, time, 0);
                var node = new NestedRenderNode(new Clip { Id = "transition:" + transition.Id }, time, null, [left, right], frame);
                return Group("track-fx:test", [node], time);
            }

            foreach (var mode in ClipBlendModes.All.Select(item => item.Id))
            foreach (var time in new[] { .17, .63 })
            {
                Compare("neutral", mode, time, [Group("outer", [
                    Group("inner-a", [Leaf("a-one", "normal", time), Leaf("b-one", mode, time)], time),
                    Group("inner-b", [Leaf("b-two", "normal", time), Leaf("a-two", mode, time)], time, mode)], time)]);
                if (mode is "normal" or "add" or "multiply" or "screen" or "color")
                {
                    Compare("mixed", mode, time, [Group("outer-mask", [
                        Group("inner-lut", [Leaf("a-one", "normal", time), Leaf("b-one", mode, time)], time),
                        Group("inner-fx", [Leaf("b-two", "normal", time), Leaf("a-two", mode, time)], time, mode)], time),
                        Group("sibling", [Transition(time, mode)], time)]);
                }
            }

            void Compare(string scenario, string mode, double time, NestedRenderNode[] nodes)
            {
                byte[] Render(GpuGroupSurface surface)
                {
                    surface.RenderOffscreen(nodes, Source);
                    var pixels = new byte[width * height * 4];
                    surface.CopyFrameBgra(pixels);
                    return pixels;
                }
                var expected = Render(control);
                Assert.True(expected.AsSpan().SequenceEqual(Render(reuse)), $"Reuse: {scenario}, {mode}, t={time}");
                Assert.True(expected.AsSpan().SequenceEqual(Render(neutral)), $"Neutral pass: {scenario}, {mode}, t={time}");
            }
        }

        ID3D11Texture2D MakeTexture(int seed)
        {
            var texture = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
                (uint)width, (uint)height, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource,
                miscFlags: ResourceOptionFlags.SharedKeyedMutex));
            var pixels = new byte[width * height * 4];
            var random = new Random(seed);
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var alpha = random.Next(256);
                pixels[i + 3] = (byte)alpha;
                for (var channel = 0; channel < 3; channel++) pixels[i + channel] = (byte)random.Next(alpha + 1);
            }
            using var mutex = texture.QueryInterface<IDXGIKeyedMutex>();
            mutex.AcquireSync(0, 1000);
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                context.UpdateSubresource(texture, 0, null, handle.AddrOfPinnedObject(), (uint)(width * 4), 0);
                context.Flush();
            }
            finally { handle.Free(); mutex.ReleaseSync(0); }
            return texture;
        }
    }
}
