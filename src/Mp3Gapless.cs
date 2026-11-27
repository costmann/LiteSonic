namespace LiteSonic;

/// <summary>
/// Gapless per le transcodifiche MP3.
/// ffmpeg scrive in pipe (non seekable) senza il frame Xing/Info con il tag LAME, quindi il client non sa
/// quanti campioni di codifica scartare: restano ~25 ms di silenzio in testa e il padding in coda, cioè lo "stacco".
/// Qui il frame Info viene costruito a mano e anteposto allo stream, con ritardo e padding esatti.
/// Si applica solo ai sorgenti lossless (es. rip da CD in FLAC), la cui durata è esatta al campione.
/// </summary>
static class Mp3Gapless
{
    // Ritardo di codifica di LAME (576) + ritardo di decodifica (529): i client scartano 1105 campioni.
    const int EncoderDelay = 576, DecoderDelay = 529, SamplesPerFrame = 1152;
    static readonly int[] BitRates = [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    static readonly string[] LosslessSuffixes = ["flac", "wav", "aif", "aiff", "wv", "ape"];

    public sealed record Plan(byte[] Header, int SampleRate, int Channels);

    public static Plan? TryCreate(string path, string suffix, int bitRateKbps)
    {
        if (!LosslessSuffixes.Contains(suffix, StringComparer.OrdinalIgnoreCase)) return null;
        try
        {
            using var f = TagLib.File.Create(path, TagLib.ReadStyle.Average);
            int srcRate = f.Properties.AudioSampleRate;
            int channels = f.Properties.AudioChannels >= 2 ? 2 : 1;
            if (srcRate <= 0 || f.Properties.Duration <= TimeSpan.Zero) return null;

            // LAME gestisce solo 32/44.1/48 kHz (MPEG-1): il resto viene ricampionato
            int rate = srcRate is 32000 or 44100 or 48000 ? srcRate : srcRate % 48000 == 0 ? 48000 : 44100;
            long samples = (long)Math.Round(f.Properties.Duration.TotalSeconds * rate);
            return new Plan(BuildInfoFrame(rate, channels, bitRateKbps, samples), rate, channels);
        }
        catch { return null; }
    }

    static byte[] BuildInfoFrame(int rate, int channels, int streamKbps, long samples)
    {
        // Il flush finale di ffmpeg/LAME produce sempre almeno un frame oltre il minimo
        long frames = (samples + EncoderDelay + DecoderDelay) / SamplesPerFrame + 1;
        int padding = (int)(frames * SamplesPerFrame - samples - EncoderDelay);

        int sideInfo = channels == 2 ? 32 : 17;
        int tagOffset = 4 + sideInfo;
        int needed = tagOffset + 4 + 4 + 4 + 4 + 100 + 4 + 36;

        // Frame Info: il più piccolo bitrate in cui entra il tag completo
        int brIdx = 0;
        while (brIdx < BitRates.Length - 1 && 144000 * BitRates[brIdx] / rate < needed) brIdx++;
        int frameSize = 144000 * BitRates[brIdx] / rate;
        int srIdx = rate switch { 44100 => 0, 48000 => 1, _ => 2 };

        var b = new byte[frameSize];
        b[0] = 0xFF; b[1] = 0xFB;                        // sync, MPEG-1 Layer III, senza CRC
        b[2] = (byte)((brIdx + 1) << 4 | srIdx << 2);
        b[3] = (byte)(channels == 2 ? 0x44 : 0xC4);      // joint stereo / mono

        long audioBytes = frames * (144000L * streamKbps / rate);
        int o = tagOffset;
        "Info"u8.CopyTo(b.AsSpan(o)); o += 4;
        WriteBE(b, o, 0x0F); o += 4;                     // flag: frames, bytes, TOC, quality
        WriteBE(b, o, (uint)frames); o += 4;
        WriteBE(b, o, (uint)Math.Min(audioBytes + frameSize, uint.MaxValue)); o += 4;
        for (int i = 0; i < 100; i++) b[o + i] = (byte)(i * 256 / 100);   // CBR: TOC lineare
        o += 100;
        o += 4;                                          // qualità

        int tag = o;
        "LAME3.100"u8.CopyTo(b.AsSpan(o));
        b[o + 9] = 0x01;                                 // revisione 0, CBR
        int delayPad = EncoderDelay << 12 | padding;
        b[o + 21] = (byte)(delayPad >> 16); b[o + 22] = (byte)(delayPad >> 8); b[o + 23] = (byte)delayPad;
        WriteBE(b, o + 28, (uint)Math.Min(audioBytes, uint.MaxValue));    // lunghezza musica
        var crc = Crc16(b.AsSpan(0, tag + 34));
        b[tag + 34] = (byte)(crc >> 8); b[tag + 35] = (byte)crc;
        return b;
    }

    static void WriteBE(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var x in data)
        {
            crc ^= x;
            for (int i = 0; i < 8; i++) crc = (ushort)((crc & 1) != 0 ? crc >> 1 ^ 0xA001 : crc >> 1);
        }
        return crc;
    }
}
