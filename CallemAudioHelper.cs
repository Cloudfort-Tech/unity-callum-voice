using System;

namespace Callum
{
    /// <summary>
    /// Audio utility methods for PCM16 conversion, resampling, and analysis.
    /// </summary>
    public static class CallemAudioHelper
    {
        /// <summary>Convert float samples (-1..1) to PCM 16-bit little-endian bytes.</summary>
        public static byte[] FloatToPcm16(float[] samples)
        {
            byte[] buffer = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                float s = Math.Max(-1f, Math.Min(1f, samples[i]));
                short sample = (short)(s < 0 ? s * 0x8000 : s * 0x7FFF);
                buffer[i * 2] = (byte)(sample & 0xFF);
                buffer[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
            }
            return buffer;
        }

        /// <summary>Convert PCM 16-bit little-endian bytes to float samples.</summary>
        public static float[] Pcm16ToFloat(byte[] pcm16)
        {
            int sampleCount = pcm16.Length / 2;
            float[] output = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                short sample = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
                output[i] = sample / 32768f;
            }
            return output;
        }

        /// <summary>Linear resampling from one sample rate to another.</summary>
        public static float[] Resample(float[] input, int fromRate, int toRate)
        {
            if (fromRate == toRate || input == null || input.Length == 0) return input;
            double ratio = (double)fromRate / toRate;
            int outputLength = (int)Math.Round(input.Length / ratio);
            if (outputLength <= 0) return input;
            float[] output = new float[outputLength];
            for (int i = 0; i < outputLength; i++)
            {
                double srcIdx = i * ratio;
                int lo = (int)srcIdx;
                int hi = Math.Min(lo + 1, input.Length - 1);
                float frac = (float)(srcIdx - lo);
                output[i] = input[lo] * (1f - frac) + input[hi] * frac;
            }
            return output;
        }

        /// <summary>Compute RMS (root mean square) level of float samples.</summary>
        public static float ComputeRms(float[] samples)
        {
            if (samples == null || samples.Length == 0) return 0f;
            float sum = 0f;
            for (int i = 0; i < samples.Length; i++) sum += samples[i] * samples[i];
            return (float)Math.Sqrt(sum / samples.Length);
        }

        /// <summary>Compute RMS level of PCM16 bytes.</summary>
        public static float ComputeRmsPcm16(byte[] pcm16)
        {
            if (pcm16 == null || pcm16.Length < 2) return 0f;
            return ComputeRms(Pcm16ToFloat(pcm16));
        }
    }
}
