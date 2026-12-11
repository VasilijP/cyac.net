namespace CYAC.Port.Audio;

/// <summary>
/// One mono sampler channel owned by a <see cref="SourceVoice"/>: resamples a <see cref="SampleSound"/> to 48 kHz
/// at a glided gain and ratio.  Allocation-free after construction; every call is made under the runtime's lock.
/// </summary>
internal sealed class SampleChannel
{
    private const double Glide = 0.002;
    private const double Silence = 1e-6;

    private SampleSound? _sound;
    private bool _loop;
    private double _position;
    private double _step;
    private double _gain;
    private double _targetGain;
    private double _ratio;
    private double _targetRatio;
    private int _start;
    private int _end;

    public bool Active => _sound is not null;

    public void Begin(SampleSound sound, double gain, double ratio, bool loop)
    {
        _sound = sound;
        _loop = loop;
        _position = 0;
        _gain = _targetGain = Math.Max(0, gain);
        _ratio = _targetRatio = Math.Max(0, ratio);
        _step = sound.Rate / AudioFormat.SampleRate;
        _start = sound.HasLoop ? sound.LoopStart : 0;
        _end = sound.HasLoop ? sound.LoopEnd : sound.Pcm.Length;
    }

    public void Set(double gain, double ratio)
    {
        _targetGain = Math.Max(0, gain);
        _targetRatio = Math.Max(0, ratio);
    }

    public void Stop() => _targetGain = 0;

    public void Clear() => _sound = null;

    public double Render()
    {
        if (_sound is not { } sound)
        {
            return 0;
        }

        _gain += (_targetGain - _gain) * Glide;
        _ratio += (_targetRatio - _ratio) * Glide;
        if (_targetGain == 0 && _gain < Silence)
        {
            _sound = null;
            return 0;
        }

        float[] pcm = sound.Pcm;
        int a = (int)_position;
        if ((uint)a >= (uint)pcm.Length)
        {
            _sound = null;
            return 0;
        }

        int b = a + 1;
        if (_loop && b >= _end)
        {
            b = _start;
        }
        else if (b >= pcm.Length)
        {
            b = pcm.Length - 1;
        }

        double value = (pcm[a] + ((pcm[b] - pcm[a]) * (_position - a))) * _gain;
        _position += _step * _ratio;
        if (_loop)
        {
            if (_position >= _end)
            {
                _position = _start + ((_position - _end) % (_end - _start));
            }
        }
        else if (_position >= pcm.Length)
        {
            _sound = null;
        }

        return value;
    }
}
