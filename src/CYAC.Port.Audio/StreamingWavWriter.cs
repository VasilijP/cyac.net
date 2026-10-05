namespace CYAC.Port.Audio;

/// <summary>
/// Writes 48 kHz stereo signed-16 PCM to a RIFF/WAVE file AS IT IS RENDERED, holding nothing but the file
/// handle: a movie's whole-replay audio track (20 minutes is ~230 MB of PCM) never sits in memory.
/// </summary>
/// <remarks>
/// The header is <see cref="WavWriter"/>'s byte for byte;
/// its two size fields are written as 0 and patched when the writer is disposed.  The float→int16
/// conversion is <see cref="WavWriter.ToInt16"/>'s scale and clamp, so a streamed file equals the file
/// <see cref="WavWriter.Write"/> would write from the same samples.
/// </remarks>
public sealed class StreamingWavWriter : IDisposable
{
    private const int HeaderBytes = 44;

    private readonly FileStream _stream;
    private byte[] _buffer = [];
    private bool _disposed;

    /// <summary>Creates the file (and its directory) and writes the provisional header.</summary>
    /// <param name="path">Where to write.</param>
    public StreamingWavWriter(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Path = System.IO.Path.GetFullPath(path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        _stream = new FileStream(Path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        WriteHeader(0);
    }

    /// <summary>The file.</summary>
    public string Path { get; }

    /// <summary>How many sample FRAMES (one left + one right) have been written.</summary>
    public long FramesWritten { get; private set; }

    /// <summary>Appends interleaved stereo float samples.</summary>
    /// <param name="interleaved">L,R,L,R… at the mixer's scale.</param>
    public void Append(ReadOnlySpan<float> interleaved)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int bytes = interleaved.Length * 2;
        if (_buffer.Length < bytes)
        {
            _buffer = new byte[bytes];
        }

        for (int i = 0; i < interleaved.Length; i++)
        {
            short sample = (short)Math.Clamp(
                (int)(interleaved[i] * AudioFormat.Int16Scale), short.MinValue, short.MaxValue);
            _buffer[2 * i] = (byte)sample;
            _buffer[(2 * i) + 1] = (byte)(sample >> 8);
        }

        _stream.Write(_buffer, 0, bytes);
        FramesWritten += interleaved.Length / AudioFormat.Channels;
    }

    /// <summary>Patches the header's sizes and closes the file.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        long dataBytes = _stream.Length - HeaderBytes;
        _stream.Position = 0;
        WriteHeader((int)Math.Min(dataBytes, int.MaxValue - 36));
        _stream.Dispose();
    }

    private void WriteHeader(int dataBytes)
    {
        using BinaryWriter writer = new BinaryWriter(_stream, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)AudioFormat.Channels);
        writer.Write(AudioFormat.SampleRate);
        writer.Write(AudioFormat.SampleRate * AudioFormat.Channels * 2);
        writer.Write((short)(AudioFormat.Channels * 2));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        writer.Flush();
    }
}
