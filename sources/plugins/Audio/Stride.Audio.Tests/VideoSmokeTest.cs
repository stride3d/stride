// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_VIDEO_FFMPEG || STRIDE_VIDEO_MEDIACODEC || STRIDE_VIDEO_AVFOUNDATION
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Xunit;
using Stride.Engine;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Media;
using Stride.Video;
using Stride.Video.Backends;

namespace Stride.Audio.Tests
{
    /// <summary>
    /// End-to-end test of the video pipeline (asset compilation + runtime decode) parameterised
    /// across every video backend registered on the current platform, and across the FFmpeg
    /// SW/HW variants where applicable.
    ///
    /// Captures are seek-driven: <see cref="VideoInstance.Seek"/> + a fixed frame budget that
    /// lets even the async backends (MediaCodec ImageReader round-trip) deliver before capture.
    /// A separate Theory plays the video and captures the frame at 0.3 s.
    /// </summary>
    public class VideoSmokeTest
    {
        // Test video: 320x240 H.264 @ 10 fps, 2 s duration. Synthetic testsrc2 pattern.
        private const string TestVideoUrl = "TestVideo";
        private const int VideoWidth = 320;
        private const int VideoHeight = 240;

        // Hard cap on how long to wait for the post-seek frame to be presented before capturing
        // whatever is there (so a genuinely stuck decode fails visibly instead of hanging).
        // Captures poll Instance.FramesPresented; this is a wall-clock deadline rather than a
        // frame budget because the emulator's frame rate collapses to ~2fps during the host
        // MediaCodec/gfxstream cold-start warmup, so a frame count is an unreliable time bound.
        // On some iOS CI runners, the simulator's first decode takes more than 60 s (2 runs in 30).
        private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(120);

        // Gold suffix: FFmpeg has both HW (D3D11VA) and SW paths controllable via
        // FFmpegVideoBackendFactory.ForceSoftwareDecode; other backends don't expose a
        // SW/HW knob from the app side so they use a bare backend-name suffix.
        private static string GoldSuffix(string backend, bool forceSW) =>
            backend == "FFmpeg" ? $"FFmpeg.{(forceSW ? "SW" : "HW")}" : backend;

        /// <summary>Per-platform Theory cells, derived at test-discovery time from whatever
        /// backends actually registered themselves via module initializers.</summary>
        public static IEnumerable<object[]> BackendCombos()
        {
            foreach (var factory in VideoBackendRegistry.Factories)
            {
                if (factory.Name == "FFmpeg")
                {
                    // SW path is always exercisable; HW path only when Direct3D 11 is the API the run
                    // loads (D3D11VA is the only hwaccel wired today).
                    yield return [factory.Name, /*forceSW*/ true];
                    if (GraphicsDevice.Platform == GraphicsPlatform.Direct3D11)
                        yield return [factory.Name, /*forceSW*/ false];
                }
                else
                {
                    // No app-controllable SW path → single cell.
                    yield return [factory.Name, /*forceSW*/ false];
                }
            }
        }

        [SkippableTheory]
        [MemberData(nameof(BackendCombos))]
        public void RunVideoSmokeTestSeek(string backend, bool forceSoftware)
        {
            Skip.If(VideoBackendRegistry.Factories.Count == 0, "No video backend registered on this platform.");
            VideoSmokeTestSeek.Run(backend, forceSoftware);
        }

        [SkippableTheory]
        [MemberData(nameof(BackendCombos))]
        public void RunVideoSmokeTestTarget(string backend, bool forceSoftware)
        {
            Skip.If(VideoBackendRegistry.Factories.Count == 0, "No video backend registered on this platform.");
            VideoSmokeTestTarget.Run(backend, forceSoftware);
        }

        [SkippableTheory]
        [MemberData(nameof(BackendCombos))]
        public void RunVideoSmokeTestPlayback(string backend, bool forceSoftware)
        {
            Skip.If(VideoBackendRegistry.Factories.Count == 0, "No video backend registered on this platform.");
            Skip.IfNot(backend == "FFmpeg" || backend == "AVFoundation",
                $"Playback test has no gold for this backend (current: {backend}).");
            VideoSmokeTestPlayback.Run(backend, forceSoftware);
        }

        private abstract class VideoTestGameBase : GameTestBase
        {
            protected readonly string Backend;
            protected readonly bool ForceSoftware;
            protected Texture VideoTarget;
            protected Entity VideoEntity;

            protected VideoTestGameBase(string backend, bool forceSoftware)
            {
                Backend = backend;
                ForceSoftware = forceSoftware;

                GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_10_0];

                VideoBackendRegistry.PreferredBackendName = backend;
#if STRIDE_VIDEO_FFMPEG
                FFmpegVideoBackendFactory.ForceSoftwareDecode = forceSoftware;
#endif

                // Fixed-step game time so captures are deterministic.
                IsFixedTimeStep = true;
                ForceOneUpdatePerDraw = true;
                IsDrawDesynchronized = false;
                TargetElapsedTime = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 60); // 60Hz
            }

            protected override async Task LoadContent()
            {
                await base.LoadContent();

                // Run after SceneSystem so SaveImage captures the same frame the decoder just wrote.
                FrameGameSystem.DrawOrder = 1000;

                var video = Content.Load<Video.Video>(TestVideoUrl);
                Assert.NotNull(video);

                VideoTarget = CreateVideoTarget();

                VideoEntity = new Entity("VideoTest")
                {
                    new VideoComponent { Source = video, Target = VideoTarget }
                };
                SceneSystem.SceneInstance.RootScene.Entities.Add(VideoEntity);
            }

            protected virtual Texture CreateVideoTarget() => Texture.New2D(GraphicsDevice, VideoWidth, VideoHeight,
                PixelFormat.R8G8B8A8_UNorm_SRgb,
                TextureFlags.ShaderResource | TextureFlags.RenderTarget);

            protected VideoInstance Instance => VideoEntity.Get<VideoComponent>().Instance!;
        }

        /// <summary>A target of another size and format than the video: it shows the video's frames
        /// at the video's size, keeps the last one after Stop, and gets its own texture back when the
        /// video component leaves the scene.</summary>
        private sealed class VideoSmokeTestTarget : VideoTestGameBase
        {
            private const int TargetSize = 16;

            public VideoSmokeTestTarget(string backend, bool forceSoftware) : base(backend, forceSoftware) { }

            internal static void Run(string backend, bool forceSoftware)
            {
                using var game = new VideoSmokeTestTarget(backend, forceSoftware);
                RunGameTest(game);
            }

            protected override Texture CreateVideoTarget() => Texture.New2D(GraphicsDevice, TargetSize, TargetSize,
                PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource);

            protected override void RegisterTests()
            {
                base.RegisterTests();

                var stopwatch = new Stopwatch();
                FrameGameSystem.Update(0, () =>
                {
                    stopwatch.Start();
                    Instance.Play();
                });

                void Attempt()
                {
                    if (Instance.FramesPresented == 0)
                    {
                        Assert.True(stopwatch.Elapsed < CaptureTimeout, $"No frame presented in {CaptureTimeout.TotalSeconds:F0} s.");
                        FrameGameSystem.Draw(FrameGameSystem.CurrentFrame + 1, Attempt);
                        return;
                    }

                    Skip.If(Backend == "FFmpeg" && !ForceSoftware && !Instance.UsesHardwareDecode,
                        "FFmpeg D3D11VA hwaccel unavailable on this device, skipping HW variant.");
                    Assert.Equal((VideoWidth, VideoHeight), (VideoTarget.Width, VideoTarget.Height));

                    Assert.Equal(PlayState.Playing, Instance.PlayState);
                    Instance.Stop();
                    Assert.Equal((VideoWidth, VideoHeight), (VideoTarget.Width, VideoTarget.Height));

                    SceneSystem.SceneInstance.RootScene.Entities.Remove(VideoEntity);
                    FrameGameSystem.Draw(FrameGameSystem.CurrentFrame + 1, () =>
                    {
                        Assert.Equal((TargetSize, TargetSize), (VideoTarget.Width, VideoTarget.Height));
                        Assert.Equal(PixelFormat.R8G8B8A8_UNorm, VideoTarget.Format);
                    });
                }
                FrameGameSystem.Draw(1, Attempt);
            }
        }

        /// <summary>Seek-driven captures: deterministic on every backend because the seek
        /// sync-wait holds <see cref="MediaSynchronizer.CurrentPresentationTime"/> until the
        /// extractor decodes the seek target, and each capture then polls
        /// <see cref="VideoInstance.FramesPresented"/> until the decoded frame has actually
        /// been uploaded to the target texture (bounded by <see cref="CaptureTimeout"/>).</summary>
        private sealed class VideoSmokeTestSeek : VideoTestGameBase
        {
            private readonly Stopwatch sinceCreation = Stopwatch.StartNew();

            public VideoSmokeTestSeek(string backend, bool forceSoftware) : base(backend, forceSoftware) { }

            internal static void Run(string backend, bool forceSoftware)
            {
                using var game = new VideoSmokeTestSeek(backend, forceSoftware);
                RunGameTest(game);
            }

            protected override void RegisterTests()
            {
                base.RegisterTests();
                var suffix = GoldSuffix(Backend, ForceSoftware);

                // Seek targets to capture, in order. Each capture waits for the post-seek frame
                // to actually be presented (Instance.FramesPresented advances past the value
                // snapshotted at seek time) rather than a fixed frame budget — the scheduler
                // clock stays frozen at the seek target, and async backends deliver the frame on
                // a worker thread with variable latency.
                var steps = new (double Seconds, string Name)[]
                {
                    (0.0, $"Initial.{suffix}"),
                    (1.0, $"SeekForward.{suffix}"),
                    (0.5, $"SeekBackward.{suffix}"),
                };
                ScheduleSeekCapture(steps, index: 0, atFrame: 0);
            }

            // Seek to the step's target, then poll until a fresh frame has been presented (or
            // the timeout) before capturing, and chain the next step from there. Each step logs
            // one line with its timings: CI runs are sometimes much slower than local ones.
            private void ScheduleSeekCapture((double Seconds, string Name)[] steps, int index, int atFrame)
            {
                if (index >= steps.Length)
                    return;

                var (seconds, name) = steps[index];
                long presentedAtSeek = 0;
                var stepTime = new Stopwatch();
                var seekTime = TimeSpan.Zero;
                var framesPolled = 0;

                FrameGameSystem.Update(atFrame, () =>
                {
                    if (index == 0)
                        TestGameLogger.Info($"VideoSmokeTestSeek: first Update {sinceCreation.Elapsed.TotalMilliseconds:F0} ms after the game was created");

                    // The deadline counts from before the seek: a seek that blocks is part of the wait.
                    stepTime.Start();
                    Instance.Seek(TimeSpan.FromSeconds(seconds));
                    seekTime = stepTime.Elapsed;
                    presentedAtSeek = Instance.FramesPresented;

                    if (index == 0)
                    {
                        // Codec init runs synchronously inside the first Seek; UsesHardwareDecode
                        // is reliable from here. Skip the HW variant on devices where D3D11VA
                        // acquisition failed (e.g. WARP on CI) instead of silently scoring a
                        // SW-fallback against a HW-suffixed gold.
                        Skip.If(Backend == "FFmpeg" && !ForceSoftware && !Instance.UsesHardwareDecode,
                            "FFmpeg D3D11VA hwaccel unavailable on this device, skipping HW variant.");
                    }
                });

                void Attempt()
                {
                    framesPolled++;
                    var presented = Instance.FramesPresented > presentedAtSeek;
                    if (presented || stepTime.Elapsed >= CaptureTimeout)
                    {
                        var waitTime = stepTime.Elapsed;
                        SaveImage(VideoTarget, name);
                        var timings = $"Seek {seekTime.TotalMilliseconds:F0} ms, capture after {waitTime.TotalMilliseconds:F0} ms, frames polled: {framesPolled}, SaveImage {(stepTime.Elapsed - waitTime).TotalMilliseconds:F0} ms";
                        if (presented)
                            TestGameLogger.Info($"VideoSmokeTestSeek {name}: frame presented ({timings})");
                        else
                            TestGameLogger.Warning($"VideoSmokeTestSeek {name}: no frame presented before the {CaptureTimeout.TotalSeconds:F0} s timeout, captured the target as it was ({timings})");
                        ScheduleSeekCapture(steps, index + 1, FrameGameSystem.CurrentFrame + 1);
                    }
                    else
                    {
                        FrameGameSystem.Draw(FrameGameSystem.CurrentFrame + 1, Attempt);
                    }
                }
                FrameGameSystem.Draw(atFrame + 1, Attempt);
            }
        }

        /// <summary>Play-based capture of the frame at 0.3 s. The capture waits for the video
        /// to reach it, not for a given tick: a backend that decodes on a worker thread presents
        /// its first frame when the decoder is ready, which varies between runs.</summary>
        private sealed class VideoSmokeTestPlayback : VideoTestGameBase
        {
            // Halfway between the frames at 0.2 s and 0.3 s, so that rounding of the frame time doesn't matter.
            private static readonly TimeSpan CaptureVideoTime = TimeSpan.FromSeconds(0.25);

            private readonly Stopwatch sincePlay = new();

            public VideoSmokeTestPlayback(string backend, bool forceSoftware) : base(backend, forceSoftware) { }

            internal static void Run(string backend, bool forceSoftware)
            {
                using var game = new VideoSmokeTestPlayback(backend, forceSoftware);
                RunGameTest(game);
            }

            protected override void RegisterTests()
            {
                base.RegisterTests();
                var suffix = GoldSuffix(Backend, ForceSoftware);

                FrameGameSystem.Update(0, () =>
                {
                    sincePlay.Start();
                    Instance.Play();
                });

                void Attempt()
                {
                    var reached = Instance.CurrentTime >= CaptureVideoTime;
                    if (reached || sincePlay.Elapsed >= CaptureTimeout)
                    {
                        Skip.If(!ForceSoftware && !Instance.UsesHardwareDecode,
                            $"{Backend} HW decode unavailable on this device (D3D11VA acquisition failed), skipping HW variant.");
                        if (!reached)
                            TestGameLogger.Warning($"VideoSmokeTestPlayback: the video was at {Instance.CurrentTime.TotalSeconds:F2} s after the {CaptureTimeout.TotalSeconds:F0} s timeout, captured the target as it was");
                        SaveImage(VideoTarget, $"Playback.{suffix}");
                    }
                    else
                    {
                        FrameGameSystem.Draw(FrameGameSystem.CurrentFrame + 1, Attempt);
                    }
                }
                FrameGameSystem.Draw(1, Attempt);
            }
        }
    }
}
#endif
