using System.Diagnostics;
using System.Globalization;
using NvVfgVk.Core.Frames;
using NvVfgVk.Core.Sdk;
using NvVfgVk.Cuda;
using NvVfgVk.Vfx;

namespace NvVfgVk.Cli.Commands;

/// <summary>Whether NVIDIA Video Frame Generation really ran on this machine, and what was seen.</summary>
/// <param name="Works">A frame was generated between two and came out between them.</param>
/// <param name="Detail">One line: what ran, or why it did not.</param>
internal readonly record struct VfgCheck(bool Works, string Detail)
{
    /// <summary>The command <c>nvvfg doctor</c> runs in a process of its own; not in the usage text.</summary>
    public const string CommandName = "vfg-check";

    private const string OkPrefix = "ok ";
    private const string FailedPrefix = "failed ";

    /// <summary>The side of the square pictures a frame is generated between.</summary>
    private const int Side = 256;

    /// <summary>The grey of the first picture and of the second, in each of R, G and B.</summary>
    private const uint Dark = 0x30;

    private const uint Light = 0xC8;

    /// <summary>
    /// <c>nvvfg vfg-check --core &lt;dir&gt; --feature &lt;dir&gt;</c>: loads the SDK there, generates one frame
    /// between two small pictures and prints one line, "ok ..." or "failed ...". Doctor runs it as a child, so that a
    /// library that crashes or hangs while loading takes the child with it and not the report.
    /// </summary>
    public static int Run(Arguments args, CliHost host)
    {
        var core = args.Option("core") ?? throw new UsageException("vfg-check needs --core <directory>.");
        var feature = args.Option("feature") ?? throw new UsageException("vfg-check needs --feature <directory>.");
        args.EnsureAllConsumed();
        VfgCheck check;
        try
        {
            check = Check(new SdkLocation(Path.GetFullPath(core), Path.GetFullPath(feature), SdkSource.Environment));
        }
#pragma warning disable CA1031 // Whatever it was, the parent is told in the one line it reads, not left with an exit code.
        catch (Exception e)
#pragma warning restore CA1031
        {
            check = new VfgCheck(false, $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ").Trim()}");
        }

        host.Out.WriteLine((check.Works ? OkPrefix : FailedPrefix) + check.Detail);
        return check.Works ? CommandDispatcher.ExitOk : CommandDispatcher.ExitCheckFailed;
    }

    /// <summary>This process's executable when it is <c>nvvfg</c> itself; null when it is a host running nvvfg's code.</summary>
    public static string? RunningProgram() =>
        Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("nvvfg", StringComparison.Ordinal) ? self : null;

    /// <summary>What the child printed, read back by the parent.</summary>
    public static VfgCheck Parse(ProcessResult? result)
    {
        if (result is not { } ran)
        {
            return new VfgCheck(false, "the check did not start, or did not finish in time");
        }

        // The last line that is a result: a library may print on its way in or out, before or after it.
        var line = ran.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith(OkPrefix, StringComparison.Ordinal) || l.StartsWith(FailedPrefix, StringComparison.Ordinal)) ?? "";
        if (ran.ExitCode == 0 && line.StartsWith(OkPrefix, StringComparison.Ordinal))
        {
            return new VfgCheck(true, line[OkPrefix.Length..]);
        }

        return line.StartsWith(FailedPrefix, StringComparison.Ordinal)
            ? new VfgCheck(false, line[FailedPrefix.Length..])
            : new VfgCheck(false, ran.ExitCode > 128
                ? $"the process loading the SDK was killed by signal {ran.ExitCode - 128}"
                : $"the process loading the SDK exited {ran.ExitCode} without a result");
    }

    /// <summary>
    /// Loads the SDK at <paramref name="sdk"/> in this process and generates the frame halfway between a dark grey
    /// picture and a light one, at the quality a game gets by default.
    /// </summary>
    public static VfgCheck Check(SdkLocation sdk)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        try
        {
            var location = new VfxSdkLocation { Directory = sdk.CoreDirectory, FeatureDirectory = sdk.FeatureDirectory, Source = VfxSdkSource.Explicit };
            if (!VfxSdk.TryLoad(location, out var reason))
            {
                return new VfgCheck(false, reason ?? "the SDK did not load");
            }

            if (!CudaDriver.TryInitialize(out var noCuda))
            {
                return new VfgCheck(false, $"CUDA does not start: {noCuda}");
            }

            if (CudaDriver.DeviceCount == 0)
            {
                return new VfgCheck(false, "the CUDA driver reports no device");
            }

            using var context = CudaContext.RetainPrimary(0);
            using var stream = CudaStream.Create(context);
            using var first = CudaDeviceBuffer.AllocateImage(context, Side, Side, PixelFormat.Bgra8);
            using var second = CudaDeviceBuffer.AllocateImage(context, Side, Side, PixelFormat.Bgra8);
            using var output = CudaDeviceBuffer.AllocateImage(context, Side, Side, PixelFormat.Bgra8);
            stream.FillFrameAsync(first.AsFrame(), Grey(Dark));
            stream.FillFrameAsync(second.AsFrame(), Grey(Light));
            stream.FillFrameAsync(output.AsFrame(), 0);
            stream.Synchronize();

            using var effect = VfgEffect.Create(stream, new VfgInstanceKey(Side, Side, PixelFormat.Bgra8, VfgMode.Medium), automaticShotChangeDetection: false);
            effect.Bind(VfgEffect.Previous, first.AsFrame());
            effect.Bind(VfgEffect.Current, second.AsFrame());
            effect.Bind(VfgEffect.Output, output.AsFrame());
            effect.Load();

            // Twice: the first run after loading takes several times longer than the ones that follow.
            effect.Run(0.5f, shotChange: false);
            stream.Synchronize();
            var started = Stopwatch.GetTimestamp();
            effect.Run(0.5f, shotChange: false);
            stream.Synchronize();
            var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            var pixels = new uint[Side * Side];
            stream.CopyFrameToHost(output.AsFrame(), pixels);
            var green = (pixels[(Side / 2 * Side) + (Side / 2)] >> 8) & 0xFF;

            // A frame between the two is between them. Black, or something outside, is an SDK that loaded but does
            // not work.
            return green is >= Dark and <= Light
                ? new VfgCheck(true, string.Create(CultureInfo.InvariantCulture, $"SDK {VfxSdk.Version} on {context.Device.Name}: a {Side}x{Side} frame generated in {ms:F2} ms"))
                : new VfgCheck(false, string.Create(CultureInfo.InvariantCulture, $"the SDK loaded and ran, but the frame between grey {Dark} and grey {Light} came out at {green}"));
        }
        catch (Exception e) when (e is VfxException or CudaException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            return new VfgCheck(false, e.Message.ReplaceLineEndings(" ").Trim());
        }
    }

    private static uint Grey(uint level) => 0xFF00_0000u | (level << 16) | (level << 8) | level;
}
