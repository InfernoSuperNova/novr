using System;
using System.Net;
using System.Net.Sockets;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOVR.Diagnostics;

// The isolated player advances by exactly one simulation tick per frame.
// Let the encoder apply backpressure rather than skipping slow frames.
internal sealed class ReplayVideo : IDisposable
{
    private readonly TcpClient _client = new();
    private readonly RenderTexture _screen;
    private readonly byte[] _pixels;

    internal ReplayVideo(int port)
    {
        _client.Connect(IPAddress.Loopback, port);
        _screen = new RenderTexture(Screen.width, Screen.height, 0, RenderTextureFormat.ARGB32);
        _screen.Create();
        _pixels = new byte[Screen.width * Screen.height * 4];
    }

    internal void Capture()
    {
        ScreenCapture.CaptureScreenshotIntoRenderTexture(_screen);
        var request = AsyncGPUReadback.Request(_screen, 0, TextureFormat.RGBA32);
        request.WaitForCompletion();
        if (request.hasError) throw new InvalidOperationException("Replay readback failed");
        request.GetData<byte>().CopyTo(_pixels);
        _client.GetStream().Write(_pixels, 0, _pixels.Length);
    }

    public void Dispose()
    {
        _client.Dispose();
        _screen.Release();
    }
}
