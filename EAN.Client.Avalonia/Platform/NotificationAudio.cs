using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace EAN.Client.Avalonia.Platform;

internal static class NotificationAudio
{
    [DllImport("winmm.dll", EntryPoint="PlaySoundW", SetLastError=false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(IntPtr sound, IntPtr module, uint flags);

    internal static async Task<bool> PlayAsync(int volume)
    {
        if(volume<=0) return false;
        using var stream=AssetLoader.Open(new Uri("avares://EAN.Client.Avalonia/Assets/ACTEVE_Opportunity.wav"));
        using var memory=new MemoryStream(); await stream.CopyToAsync(memory);
        byte[] wav=memory.ToArray();
        // Existing bundled sound is 16-bit PCM. Scale samples, not system-wide volume.
        if(!ScalePcm(wav,Math.Clamp(volume,0,100))) return false;
        if(OperatingSystem.IsWindows()) return await Task.Run(()=>
        {
            var pin=GCHandle.Alloc(wav,GCHandleType.Pinned);
            try { return PlaySound(pin.AddrOfPinnedObject(),IntPtr.Zero,0x0004|0x0002); } // SND_MEMORY | SND_NODEFAULT, synchronous
            finally { pin.Free(); }
        });
        if(!OperatingSystem.IsLinux()) return false;
        foreach(string executable in new[]{"paplay","aplay"})
        {
            using var process=new Process { StartInfo=new ProcessStartInfo(executable) { UseShellExecute=false, RedirectStandardInput=true, RedirectStandardError=true, RedirectStandardOutput=true, CreateNoWindow=true } };
            if(executable=="aplay") process.StartInfo.ArgumentList.Add("-q");
            try
            {
                if(!process.Start()) continue;
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var error=process.StandardError.ReadToEndAsync(timeout.Token);
                var output=process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.StandardInput.BaseStream.WriteAsync(wav,timeout.Token);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(error,output);
                if(process.ExitCode==0) return true;
            }
            catch { try { if(!process.HasExited) process.Kill(entireProcessTree:true); } catch { } }
        }
        return false;
    }
    private static bool ScalePcm(byte[] wav,int volume)
    {
        if(wav.Length<44 || !wav.AsSpan(0,4).SequenceEqual("RIFF"u8) || !wav.AsSpan(8,4).SequenceEqual("WAVE"u8)) return false;
        bool pcm16=false;
        for(int pos=12;pos<=wav.Length-8;)
        {
            int size=BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(pos+4,4));
            int start=pos+8;
            if(size<0 || size>wav.Length-start) return false;
            if(wav.AsSpan(pos,4).SequenceEqual("fmt "u8) && size>=16)
                pcm16=BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(start,2))==1 && BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(start+14,2))==16;
            if(wav.AsSpan(pos,4).SequenceEqual("data"u8))
            {
                if(!pcm16 || size%2!=0) return false;
                for(int i=start;i<start+size;i+=2)
                {
                    short sample=BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(i,2));
                    BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(i,2),(short)(sample*volume/100));
                }
                return true;
            }
            pos=start+size+(size&1);
        }
        return false;
    }
}
