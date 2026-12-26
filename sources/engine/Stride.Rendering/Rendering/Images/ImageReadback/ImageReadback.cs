// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics;

using Stride.Graphics;

namespace Stride.Rendering.Images
{
    /// <summary>
    /// Allow readback a Texture from GPU to CPU with a frame delay count to avoid blocking read.
    /// </summary>
    /// <typeparam name="T">Pixel struct that should match the input texture format</typeparam>
    /// <remarks>
    /// Each frame copies the input with a <see cref="TextureReadback"/> and takes the newest copy the GPU is done with,
    /// without waiting for the GPU.
    /// </remarks>
    public class ImageReadback<T> : ImageEffect where T : unmanaged
    {
        private TextureReadback readback;
        private int copiesWithoutResult;
        private T[] result;

        private Texture inputTexture;

        private int frameDelayCount;
        private int previousStageCount;

        private readonly Stopwatch clock;

        /// <summary>
        /// Initializes a new instance of the <see cref="ImageReadback{T}"/> class.
        /// </summary>
        public ImageReadback()
        {
            FrameDelayCount = 16;
            clock = new Stopwatch();
        }

        /// <summary>
        /// Gets or sets the number of copies of the input the GPU may not have run yet. Default is <c>16</c>.
        /// </summary>
        /// <value>The frame delay count.</value>
        public int FrameDelayCount
        {
            get
            {
                return frameDelayCount;
            }
            set
            {
                if (value <= 0)
                {
                    throw new ArgumentOutOfRangeException("value", "Expecting a value > 0");
                }

                frameDelayCount = value;
            }
        }

        /// <summary>
        /// Gets a boolean indicating whether a result is available from <see cref="Result"/>.
        /// </summary>
        /// <value>A result available.</value>
        public bool IsResultAvailable { get; private set; }

        /// <summary>
        /// Gets a boolean indicating whether the readback is slow: the GPU has run none of the last <see cref="FrameDelayCount"/>
        /// copies, or <see cref="ForceGetLatestBlocking"/> waited for the GPU.
        /// </summary>
        /// <value>The readback is slow.</value>
        public bool IsSlow { get; private set; }

        /// <summary>
        /// Gets or sets a value indicating whether each frame reads its own copy of the input back, flushing the Command List
        /// and waiting for the GPU. For tools and tests: it stalls the frame.
        /// </summary>
        /// <value><c>true</c> to wait for the copy of the frame; otherwise, <c>false</c>.</value>
        public bool ForceGetLatestBlocking { get; set; }

        /// <summary>
        /// Gets the elapsed time to query the result.
        /// </summary>
        /// <value>The elapsed time.</value>
        public TimeSpan ElapsedTime
        {
            get
            {
                return clock.Elapsed;
            }
        }

        /// <summary>
        /// Gets the result pixels, only valid if <see cref="IsResultAvailable"/>
        /// </summary>
        /// <value>The result.</value>
        public T[] Result
        {
            get
            {
                return result;
            }
        }

        public override void Reset()
        {
            // Forget the copies of earlier frames
            DisposeStaging();
            base.Reset();
        }

        protected override void DrawCore(RenderDrawContext context)
        {
            var input = GetSafeInput(0);

            // Start the clock
            clock.Restart();

            // Make sure that we have all staging prepared
            EnsureStaging(input);

            IsResultAvailable = false;
            IsSlow = false;

            if (ForceGetLatestBlocking)
            {
                readback.Copy(context.CommandList, input);
                readback.Wait(context.CommandList);
                IsResultAvailable = readback.TryGetData<T>(result);
                IsSlow = true;
            }
            else
            {
                // The newest copy the GPU is done with, of an earlier frame
                IsResultAvailable = readback.TryGetData<T>(result);
                copiesWithoutResult = IsResultAvailable ? 0 : copiesWithoutResult + 1;
                IsSlow = copiesWithoutResult > FrameDelayCount;
                readback.Copy(context.CommandList, input);
            }

            // Stop the clock.
            clock.Stop();
        }

        private void EnsureStaging(Texture input)
        {
            // A new read-back when the input changes
            if (readback is null || inputTexture != input || previousStageCount != frameDelayCount)
            {
                DisposeStaging();

                if (input != null)
                {
                    // Allocate result data
                    result = new T[input.CalculatePixelDataCount<T>()];
                    readback = new TextureReadback(input.GraphicsDevice, FrameDelayCount);
                }

                previousStageCount = frameDelayCount;
                inputTexture = input;
            }
        }

        private void DisposeStaging()
        {
            readback?.Dispose();
            readback = null;
            copiesWithoutResult = 0;
        }

        protected override void Destroy()
        {
            DisposeStaging();
            base.Destroy();
        }
    }
}
