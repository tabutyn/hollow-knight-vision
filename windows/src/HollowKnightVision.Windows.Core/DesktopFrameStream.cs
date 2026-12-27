using System.Buffers.Binary;

namespace HollowKnightVision.Windows.Core;

public readonly record struct DesktopCaptureTarget(long WindowHandle, int ProcessId);

public sealed record DesktopCaptureSample(BgraFrame Frame, InputButtons? NativeInput, DesktopCaptureTarget Target);

/// <summary>Normalized frames sent from the capture process to the desktop.</summary>
public static class DesktopFrameStream
{
    private const int Width = FrameGeometry.ReferenceWidth;
    private const int Height = FrameGeometry.ReferenceHeight;
    private const int Stride = Width * BgraFrame.BytesPerPixel;
    private const int TimestampOffset = sizeof(long);
    private const int InputOffset = 2 * sizeof(long);
    private const int WindowOffset = InputOffset + sizeof(ushort);
    private const int ProcessOffset = WindowOffset + sizeof(long);
    private const int HeaderSize = ProcessOffset + sizeof(int);
    private const ushort Unavailable = ushort.MaxValue;
    private const InputButtons NativeButtons = InputButtons.Left | InputButtons.Right | InputButtons.Up | InputButtons.Down
        | InputButtons.ActionA | InputButtons.ActionZ | InputButtons.ActionX | InputButtons.Inventory
        | InputButtons.PauseMenu | InputButtons.SkillAbilities;

    public static void Write(Stream output, BgraFrame frame, DesktopCaptureTarget target, InputButtons? nativeInput)
    {
        if (frame.Width != Width || frame.Height != Height || frame.Stride != Stride)
            throw new ArgumentException("The desktop stream requires normalized BGRA frames.", nameof(frame));

        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteInt64LittleEndian(header, frame.CaptureId);
        BinaryPrimitives.WriteInt64LittleEndian(header[TimestampOffset..], frame.ObservedAt.UtcTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(header[InputOffset..],
            nativeInput is { } buttons ? (ushort)(buttons & NativeButtons) : Unavailable);
        BinaryPrimitives.WriteInt64LittleEndian(header[WindowOffset..], target.WindowHandle);
        BinaryPrimitives.WriteInt32LittleEndian(header[ProcessOffset..], target.ProcessId);
        output.Write(header);
        output.Write(frame.Pixels.AsSpan(0, Stride * Height));
    }

    public static async ValueTask<DesktopCaptureSample?> ReadAsync(Stream input, CancellationToken cancellationToken)
    {
        var header = new byte[HeaderSize];
        var read = await input.ReadAsync(header, cancellationToken).ConfigureAwait(false);
        if (read == 0) return null;
        await input.ReadExactlyAsync(header.AsMemory(read), cancellationToken).ConfigureAwait(false);
        var captureId = BinaryPrimitives.ReadInt64LittleEndian(header);
        var ticks = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(TimestampOffset));
        var buttons = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(InputOffset));
        var window = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(WindowOffset));
        var process = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(ProcessOffset));
        if (captureId <= 0 || ticks < 0 || ticks > DateTime.MaxValue.Ticks || window == 0 || process <= 0
            || buttons != Unavailable && (buttons & ~(ushort)NativeButtons) != 0)
            throw new InvalidDataException("The capture process sent an invalid frame header.");

        var pixels = GC.AllocateUninitializedArray<byte>(Stride * Height);
        await input.ReadExactlyAsync(pixels, cancellationToken).ConfigureAwait(false);
        return new(new BgraFrame(Width, Height, Stride, pixels, captureId, new DateTimeOffset(ticks, TimeSpan.Zero)),
            buttons == Unavailable ? null : (InputButtons)buttons, new(window, process));
    }
}
