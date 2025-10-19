using System;
using System.Threading;
using System.Threading.Tasks;
using HokuyoUam05lpt301Prototype;

if (Array.Exists(args, a => string.Equals(a, "--crc-test", StringComparison.OrdinalIgnoreCase)))
{
    CrcPlayground.Run();
    return;
}

var options = CliOptions.Parse(args);

Console.WriteLine($"Starting Hokuyo UAM client at {options.Ip}:{options.Port}");
Console.WriteLine("Press Enter or Ctrl+C to stop.");

var exitTcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    exitTcs.TrySetResult(null);
};

_ = Task.Run(() =>
{
    Console.ReadLine();
    exitTcs.TrySetResult(null);
});

await using var client = new UamClient(options.Ip, options.Port);

client.OnConnected = () => Console.WriteLine("[client] connected");
client.OnDisconnected = () => Console.WriteLine("[client] disconnected");
client.OnError = ex => Console.WriteLine($"[client] error {ex.GetType().Name}: {ex.Message}");

client.CommandSent += ascii =>
{
    if (options.Verbose)
    {
        Console.WriteLine($"[tx] {ascii}");
    }
};

client.RawFrameReceived += ascii =>
{
    if (options.Verbose)
    {
        Console.WriteLine($"[rx] {ascii}");
    }
};

client.ReplyReceived += frame =>
{
    if (frame is null || !string.Equals(frame.Header, "VR", StringComparison.Ordinal))
    {
        return;
    }

    Console.WriteLine($"[vr00] status={frame.Status} raw='{FormatAscii(frame.RawData)}'");
};

int framesSeen = 0;

client.FrameReceived += frame =>
{
    if (!frame.HasDistanceData)
    {
        return;
    }

    framesSeen++;
    int take = Math.Min(options.SampleCount, frame.Distance.Length);
    Console.WriteLine($"[ar02] points={frame.Distance.Length} first{take}={string.Join(' ', frame.Distance.AsSpan(0, take).ToArray())}");

    if (options.FrameLimit > 0 && framesSeen >= options.FrameLimit)
    {
        Console.WriteLine("frame limit reached");
        exitTcs.TrySetResult(null);
    }
};

try
{
    client.Start();

    if (options.DurationSeconds > 0)
    {
        using var durationCts = new CancellationTokenSource(TimeSpan.FromSeconds(options.DurationSeconds));
        await Task.WhenAny(exitTcs.Task, Task.Delay(Timeout.InfiniteTimeSpan, durationCts.Token));
    }
    else
    {
        await exitTcs.Task;
    }
}
catch (Exception ex)
{
    Console.WriteLine($"fatal: {ex.Message}");
}

Console.WriteLine("client stopped");

static string FormatAscii(byte[] data)
{
    if (data.Length == 0)
    {
        return "(no data)";
    }

    Span<char> chars = stackalloc char[data.Length];
    int count = 0;
    foreach (byte b in data)
    {
        chars[count++] = b is >= 0x20 and <= 0x7E ? (char)b : '.';
    }

    return new string(chars[..count]);
}

internal sealed record CliOptions
{
    public string Ip { get; init; } = "192.168.0.10";
    public int Port { get; init; } = 10940;
    public int FrameLimit { get; init; } = 0;
    public int SampleCount { get; init; } = 5;
    public int DurationSeconds { get; init; } = 0;
    public bool Verbose { get; init; }

    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();
        foreach (var arg in args)
        {
            if (TryMatch(arg, "--ip", out var value))
            {
                options = options with { Ip = value };
            }
            else if (TryMatch(arg, "--port", out value) && int.TryParse(value, out var port))
            {
                options = options with { Port = port };
            }
            else if (TryMatch(arg, "--frames", out value) && int.TryParse(value, out var frames))
            {
                options = options with { FrameLimit = Math.Max(0, frames) };
            }
            else if (TryMatch(arg, "--sample", out value) && int.TryParse(value, out var sample))
            {
                options = options with { SampleCount = Math.Max(1, sample) };
            }
            else if (TryMatch(arg, "--duration", out value) && int.TryParse(value, out var seconds))
            {
                options = options with { DurationSeconds = Math.Max(0, seconds) };
            }
            else if (string.Equals(arg, "--verbose", StringComparison.OrdinalIgnoreCase))
            {
                options = options with { Verbose = true };
            }
        }

        return options;
    }

    private static bool TryMatch(string argument, string prefix, out string value)
    {
        if (argument.StartsWith(prefix + "=", StringComparison.OrdinalIgnoreCase))
        {
            value = argument[(prefix.Length + 1)..];
            return true;
        }

        value = string.Empty;
        return false;
    }
}
