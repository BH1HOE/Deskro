using System;
using System.Collections.Generic;
using NAudio.Wave;

namespace DesktopNotes
{
    /// <summary>
    /// 机械键盘音效：按合成方式现场预生成几组样本，敲键时随机挑一组播放，不依赖外部音频文件。
    /// 声音由三层叠出来：极短的塑料“咔”冲击、中频的键帽撞击噪声、低频的轴上膛“咚”。
    /// 三种风格：0 清脆（青轴）、1 厚实（茶/红轴）、2 轻柔（静音轴）。
    /// </summary>
    internal class MechKeys : IWaveProvider
    {
        private const int Rate = 44100;
        private readonly WaveFormat _fmt = new WaveFormat(Rate, 16, 1);
        public WaveFormat WaveFormat { get { return _fmt; } }

        private class Voice
        {
            public float[] Data;
            public int Pos;
            public float Amp;
        }

        private readonly List<Voice> _voices = new List<Voice>();
        private readonly Random _rnd = new Random(20261212);
        private readonly object _lk = new object();

        private readonly float[][] _press;
        private readonly float[][] _rel;

        public MechKeys() : this(0) { }

        public MechKeys(int style)
        {
            if (style < 0 || style > 2) style = 0;
            _press = new float[10][];
            _rel = new float[6][];
            for (int i = 0; i < _press.Length; i++) _press[i] = Build(true, style, 1000 + i * 37);
            for (int i = 0; i < _rel.Length; i++) _rel[i] = Build(false, style, 7000 + i * 41);
        }

        // ---------------- 样本合成 ----------------
        private static float[] Build(bool press, int style, int seed)
        {
            var rnd = new Random(seed);
            double pv = 0.92 + rnd.NextDouble() * 0.16;          // 每颗键的细微音高差异
            double len = press ? 0.115 : 0.090;
            int n = (int)(Rate * len);
            var d = new float[n];

            // 风格参数：冲击高频、键帽撞击中心、低频厚度
            double hpF, clackF, clackTau, thockF, thockTau, bodyF;
            double gClick, gClack, gThock;
            if (style == 0)      // 清脆
            {
                hpF = 3000; clackF = 1650; clackTau = 0.011;
                thockF = 150; thockTau = 0.030; bodyF = 720;
                gClick = 0.42; gClack = 0.72; gThock = 0.28;
            }
            else if (style == 1) // 厚实
            {
                hpF = 2000; clackF = 1050; clackTau = 0.016;
                thockF = 110; thockTau = 0.045; bodyF = 480;
                gClick = 0.30; gClack = 0.78; gThock = 0.48;
            }
            else                 // 轻柔
            {
                hpF = 1000; clackF = 620; clackTau = 0.009;
                thockF = 190; thockTau = 0.014; bodyF = 320;
                gClick = 0.08; gClack = 0.50; gThock = 0.20;
            }

            if (!press) { clackF *= 0.72; thockF *= 0.85; thockTau *= 0.8; gClick *= 0.45; gClack *= 0.72; gThock *= 0.7; }

            // 1) 塑料冲击：高通噪声，几毫秒的“咔”
            var click = BandNoise(n, hpF * pv, 0.8, press ? 0.0028 : 0.0018, rnd, false);
            for (int i = 0; i < n; i++) d[i] += (float)(click[i] * gClick);

            // 2) 键帽撞击：带通噪声，主体
            var clack = BandNoise(n, clackF * pv, 1.9, clackTau, rnd, true);
            for (int i = 0; i < n; i++) d[i] += (float)(clack[i] * gClack * 0.9);

            // 3) 另一层更低的带通，给出“实体感”
            var body = BandNoise(n, bodyF * pv, 1.1, clackTau * 1.7, rnd, true);
            for (int i = 0; i < n; i++) d[i] += (float)(body[i] * 0.34);

            // 4) 轴体到底：低频“咚”，带轻微下滑音
            AddThock(d, thockF * pv, gThock, thockTau);

            // 5) 尾端一点点箱体共鸣，避免声音突然断掉
            AddSine(d, 2400 * pv, 0.035, 0.010);
            AddSine(d, 3300 * pv, 0.020, 0.007);

            // 归一化 + 首尾淡入淡出，避免爆音
            double peak = 0;
            for (int i = 0; i < n; i++) { double a = Math.Abs(d[i]); if (a > peak) peak = a; }
            double target = press ? (style == 2 ? 0.30 : 0.40) : (style == 2 ? 0.18 : 0.24);
            double k = peak > 1e-6 ? target / peak : 0;
            int fin = (int)(Rate * 0.0004);
            int fout = (int)(Rate * 0.012);
            for (int i = 0; i < n; i++)
            {
                double v = d[i] * k;
                if (i < fin) v *= (double)i / fin;
                if (i > n - fout) v *= (double)(n - i) / fout;
                d[i] = (float)v;
            }
            return d;
        }

        private static float[] BandNoise(int n, double fc, double q, double tau, Random rnd, bool body)
        {
            var buf = new float[n];
            double w0 = 2 * Math.PI * fc / Rate;
            double alpha = Math.Sin(w0) / (2 * q);
            double a0 = 1 + alpha;
            double b0 = alpha / a0, b2 = -alpha / a0;
            double a1 = -2 * Math.Cos(w0) / a0, a2 = (1 - alpha) / a0;

            double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            double tauUse = tau;
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / Rate;
                double env = Math.Exp(-t / tauUse);
                double x = rnd.NextDouble() * 2 - 1;
                double y = b0 * x + b2 * x2 - a1 * y1 - a2 * y2;
                x2 = x1; x1 = x;
                y2 = y1; y1 = y;
                buf[i] = (float)(y * env * (body ? 1.0 : 1.4));
            }
            return buf;
        }

        private static void AddThock(float[] d, double f0, double amp, double tau)
        {
            // 频率略微下滑，像轴芯撞到底
            double ph = 0;
            for (int i = 0; i < d.Length; i++)
            {
                double t = (double)i / Rate;
                double f = f0 * (1 + 0.35 * Math.Exp(-t / (tau * 0.6)));
                ph += 2 * Math.PI * f / Rate;
                double env = Math.Exp(-t / tau);
                d[i] += (float)((Math.Sin(ph) + 0.35 * Math.Sin(ph * 2)) * env * amp);
            }
        }

        private static void AddSine(float[] d, double f, double amp, double tau)
        {
            for (int i = 0; i < d.Length; i++)
            {
                double t = (double)i / Rate;
                d[i] += (float)(Math.Sin(2 * Math.PI * f * t) * Math.Exp(-t / tau) * amp);
            }
        }

        // ---------------- 播放 ----------------
        public void Push(bool press)
        {
            var lib = press ? _press : _rel;
            var data = lib[_rnd.Next(lib.Length)];
            lock (_lk)
            {
                if (_voices.Count > 14) _voices.RemoveAt(0);
                _voices.Add(new Voice { Data = data, Pos = 0, Amp = 1f });
            }
        }

        public void Clear()
        {
            lock (_lk) _voices.Clear();
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int n = count / 2;
            var acc = new float[n];
            lock (_lk)
            {
                for (int v = _voices.Count - 1; v >= 0; v--)
                {
                    var vo = _voices[v];
                    int use = Math.Min(vo.Data.Length - vo.Pos, n);
                    for (int i = 0; i < use; i++) acc[i] += vo.Data[vo.Pos + i] * vo.Amp;
                    vo.Pos += use;
                    if (vo.Pos >= vo.Data.Length) _voices.RemoveAt(v);
                }
            }
            for (int i = 0; i < n; i++)
            {
                float x = acc[i];
                if (x > 1f) x = 1f; else if (x < -1f) x = -1f;
                short sv = (short)(x * 32767f);
                buffer[offset + i * 2] = (byte)(sv & 0xFF);
                buffer[offset + i * 2 + 1] = (byte)((sv >> 8) & 0xFF);
            }
            return count;
        }
    }
}