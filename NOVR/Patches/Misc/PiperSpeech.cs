using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BepInEx;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NOVR;

internal static class PiperSpeech
{
    private static readonly SemaphoreSlim Speaker = new(1);
    private static int _pending;
    private static string DirectoryPath => Path.Combine(Paths.BepInExRootPath, "NOVR-Piper");

    [DllImport("ntdll.dll", EntryPoint = "wine_get_version")]
    private static extern IntPtr WineVersion();

    internal static void Install(Harmony harmony)
    {
        if (!Directory.Exists(DirectoryPath)) return;
        try
        {
            if (WineVersion() == IntPtr.Zero) return;
            foreach (var file in new[] { "piper.exe", "voice.onnx", "voice.onnx.json" })
                if (!File.Exists(Path.Combine(DirectoryPath, file)))
                {
                    NOVRLog.Warning($"Piper missing {file}. Keeping game speech.");
                    return;
                }

            harmony.Patch(AccessTools.Method(typeof(WindowsTTS), "SpeakAsync"),
                prefix: new HarmonyMethod(typeof(PiperSpeech), nameof(Prefix)));
            NOVRLog.Info("Proton chat speech enabled with Piper.");
        }
        catch (EntryPointNotFoundException) { } // Native Windows
        catch (Exception ex) { NOVRLog.Warning($"Cannot enable Piper: {ex.Message}"); }
    }

    private static bool Prefix(int __0, int __1, string __2, ref UniTask __result)
    {
        __result = Speak(__0, __1, __2);
        return false;
    }

    private static async UniTask Speak(int rate, int volume, string text)
    {
        if (volume <= 0 || string.IsNullOrWhiteSpace(text)) return;
        // Keep a burst of multiplayer messages from creating a long backlog.
        if (Interlocked.Increment(ref _pending) > 4)
        {
            Interlocked.Decrement(ref _pending);
            return;
        }

        await Speaker.WaitAsync();
        AudioClip? clip = null;
        GameObject? player = null;
        try
        {
            var samples = await UniTask.RunOnThreadPool(() => Synthesize(rate, text));
            await UniTask.SwitchToMainThread();
            clip = AudioClip.Create("NOVR chat", samples.Length, 1, 22050, false,
                buffer => Array.Copy(samples, buffer, buffer.Length));
            player = new GameObject("NOVR chat speech");
            Object.DontDestroyOnLoad(player);
            var source = player.AddComponent<AudioSource>();
            source.ignoreListenerPause = true;
            source.volume = Mathf.Clamp01(volume / 100f);
            source.clip = clip;
            source.Play();
            while (source && source.isPlaying) await UniTask.Yield();
        }
        catch (Exception ex) { NOVRLog.Warning($"Piper speech failed: {ex.Message}"); }
        finally
        {
            if (player) Object.Destroy(player);
            if (clip) Object.Destroy(clip);
            Interlocked.Decrement(ref _pending);
            Speaker.Release();
        }
    }

    private static float[] Synthesize(int rate, string text)
    {
        var duration = Math.Pow(2, -Math.Max(-10, Math.Min(rate, 10)) / 10.0);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(DirectoryPath, "piper.exe"),
                WorkingDirectory = DirectoryPath,
                Arguments = "-m voice.onnx --output_raw --length_scale " + duration.ToString(CultureInfo.InvariantCulture),
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            }
        };
        process.Start();
        try
        {
            // Only send chat as UTF-8 data. Never pass it as arguments or a file name.
            if (text.Length > 512) text = text.Substring(0, 512);
            var input = Encoding.UTF8.GetBytes(text.Replace('\n', ' ').Replace('\r', ' ') + "\n");
            process.StandardInput.BaseStream.Write(input, 0, input.Length);
            process.StandardInput.Close();
            using var pcm = new MemoryStream();
            var read = process.StandardOutput.BaseStream.CopyToAsync(pcm);
            if (!process.WaitForExit(15000) || !read.Wait(1000))
                throw new TimeoutException("Synthesis timed out.");
            if (process.ExitCode != 0 || pcm.Length < 2)
                throw new InvalidOperationException($"No speech generated (exit {process.ExitCode}).");

            // Lessac medium produces mono 16-bit little-endian PCM at 22.05 kHz.
            var bytes = pcm.GetBuffer();
            var samples = new float[pcm.Length / 2];
            for (var i = 0; i < samples.Length; i++)
                samples[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
            return samples;
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }
}
