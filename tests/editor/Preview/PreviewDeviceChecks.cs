using System.Reflection;
using System.Runtime.InteropServices;
using Stride.Audio;
using Stride.Graphics;

internal static class PreviewDeviceChecks
{
    internal static unsafe void Run()
    {
        var field = typeof(GraphicsDevice).GetField("nativeDeviceContext", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int i = 0; i < 3; i++)
        {
            using var device = GraphicsDevice.New(DeviceCreationFlags.None, GraphicsProfile.Level_11_0);
            var pointer = (nint)Pointer.Unbox(field.GetValue(device)!);
            // Keep the context alive until we sample its final reference count.
            Marshal.AddRef(pointer);
            try
            {
                if ((nint)Pointer.Unbox(field.GetValue(device)!) != pointer) throw new Exception("Active context changed.");
                device.Dispose();
            }
            finally
            {
                if (Marshal.Release(pointer) != 0) throw new Exception("The retired context still has native owners.");
            }
        }
        Console.WriteLine("PASS three native D3D11 contexts reached zero references after disposal and duplicate cleanup.");
        CheckAudioRetirement();
    }

    private static void CheckAudioRetirement()
    {
        var field = typeof(AudioEngine).GetField("AudioDevice", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int i = 0; i < 3; i++)
        {
            using var engine = AudioEngineFactory.NewAudioEngine(new AudioDevice());
            var device = (nint)field.FieldType.GetField("Ptr")!.GetValue(field.GetValue(engine))!;
            var audio = Marshal.ReadIntPtr(device);
            Marshal.AddRef(audio);
            try
            {
                engine.Update();
                engine.Dispose();
            }
            finally
            {
                if (Marshal.Release(audio) != 0) throw new Exception("The retired audio engine still has native owners.");
            }
        }
        Console.WriteLine("PASS three XAudio2 engines released their final creation reference.");
    }
}
