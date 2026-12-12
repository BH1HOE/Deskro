using System;
using System.Collections.Generic;
using NAudio.Wave;

namespace DesktopNotes
{
    /// <summary>
    /// 键盘弹奏：每按一下键，弹出当前曲子的下一个音，整首走完自动从头循环。
    /// 音色用真实采样（内嵌在 PetPianoSample.cs 里）重采样生成，一个音一个音地走，不留回音。
    /// </summary>
    internal class MelodyKeys : IWaveProvider
    {
        private const int Rate = 48000;                      // 跟着系统声卡走，避免驱动重采样带来杂音
        private readonly WaveFormat _fmt = new WaveFormat(Rate, 16, 2);
        public WaveFormat WaveFormat { get { return _fmt; } }

        public static readonly string[] SongNames = { "生日快乐", "粉刷匠", "小星星" };

        private static readonly int[][] Songs =
        {
            // 《生日快乐》：5 5 6 5 1 7 / 5 5 6 5 2 1 / 5 5 5̇ 3̇ 1̇ 7 6 / 4 4 3 1 2 1
            new int[]
            {
                67, 67, 69, 67, 72, 71,       // 祝你生日快乐（G G A G C B）
                67, 67, 69, 67, 74, 72,       // 祝你生日快乐（G G A G D C）
                67, 67, 79, 76, 72, 71, 69,   // 祝你生日快乐（G G G' E C B A）
                77, 77, 76, 72, 74, 72        // 祝你生日快乐（F F E C D C）
            },
            // 《我是一个粉刷匠》1=C：5 3 5 3 | 5 3 1 | 2 4 3 2 | 5 -
            new int[]
            {
                79, 76, 79, 76, 79, 76, 72, 74, 77, 76, 74, 79,   // 我是一个粉刷匠，粉刷本领强
                79, 76, 79, 76, 79, 76, 72, 74, 77, 76, 74, 72,   // 我要把那新房子，刷得更漂亮
                74, 74, 77, 77, 76, 72, 79, 74, 77, 76, 74, 79,   // 刷了房顶又刷墙，刷子飞舞忙
                79, 76, 79, 76, 79, 76, 72, 74, 77, 76, 74, 72    // 哎呀我的小鼻子，变呀变了样
            },
            // 《小星星》：1 1 5 5 6 6 5 / 4 4 3 3 2 2 1 ...
            new int[]
            {
                72, 72, 79, 79, 81, 81, 79,   // 一闪一闪亮晶晶
                77, 77, 76, 76, 74, 74, 72,   // 满天都是小星星
                79, 79, 77, 77, 76, 76, 74,   // 挂在天上放光明
                79, 79, 77, 77, 76, 76, 74,   // 好像许多小眼睛
                72, 72, 79, 79, 81, 81, 79,   // 一闪一闪亮晶晶
                77, 77, 76, 76, 74, 74, 72    // 满天都是小星星
            }
        };

        private class Voice
        {
            public float[] Data;
            public int Pos;
            public bool Cutting;   // 被下一个音顶掉，正在快速收尾
            public int CutPos;
        }

        private const int CutLen = 500;   // 收尾淡出约 10ms：快打时旧音断得不硬，不会出"啪"的爆点
        private float[] _acc;             // 复用的混音缓冲，避免每次回调都分配内存

        private readonly Dictionary<int, float[]> _notes = new Dictionary<int, float[]>();
        private readonly List<Voice> _voices = new List<Voice>();
        private readonly object _lk = new object();
        private readonly Random _rnd = new Random(20261212);
        private int _step;
        private int _song;

        public MelodyKeys() : this(0) { }

        public MelodyKeys(int song)
        {
            // 预生成三首曲子里用到的所有音，启动时一次算好
            foreach (var s in Songs)
                foreach (int m in s)
                    if (!_notes.ContainsKey(m)) _notes[m] = BuildNote(m);
            SetSong(song);
        }

        /// <summary>切换曲子（0 生日快乐 / 1 我是一个粉刷匠 / 2 小星星），并从第一个音重新开始。</summary>
        public void SetSong(int song)
        {
            if (song < 0 || song >= Songs.Length) song = 0;
            _song = song;
            _step = 0;
            lock (_lk) _voices.Clear();
        }

        public int SongIndex { get { return _song; } }

        // ---------------- 音色（干净钢琴） ----------------
        private static float[] BuildNote(int midi)
        {
            // 纯正弦泛音叠加，泛音幅度取自采样实测（1 : 0.29 : 0.09 : 0.06 …），
            // 不带任何录音素材的噪声、编码毛刺和低频起伏，所以怎么放大都不会"呜噜"或发劈。
            double f0 = 440.0 * Math.Pow(2, (midi - 69) / 12.0);
            int n = (int)(Rate * 0.16);
            var d = new float[n];

            double[] amp = { 1.00, 0.29, 0.09, 0.06, 0.035, 0.020, 0.012, 0.008 };
            for (int k = 1; k <= amp.Length; k++)
            {
                double fk = f0 * k;
                if (fk > 6000) break;
                double tau = 0.05 / (1 + 0.6 * (k - 1));      // 高次泛音收得更快
                for (int i = 0; i < n; i++)
                {
                    double t = (double)i / Rate;
                    double env = Math.Exp(-t / tau) * Math.Min(1.0, t / 0.002);
                    d[i] += (float)(Math.Sin(2 * Math.PI * fk * t) * env * amp[k - 1]);
                }
            }

            // 5kHz 一阶低通：把小音箱最容易顶破的那点毛刺压掉
            LowPass(d, 5000.0);

            // 归一化到自己留足余量（两个音叠加也不超过 0.36），末尾 12ms 收干
            double peak = 0;
            for (int i = 0; i < n; i++) { double a = Math.Abs(d[i]); if (a > peak) peak = a; }
            double kk = peak > 1e-6 ? 0.13 / peak : 0;
            int fout = (int)(Rate * 0.012);
            for (int i = 0; i < n; i++)
            {
                double v = d[i] * kk;
                if (i > n - fout) v *= (double)(n - i) / fout;
                d[i] = (float)v;
            }
            return d;
        }

        /// <summary>一阶低通。</summary>
        private static void LowPass(float[] d, double fc)
        {
            double a = Math.Exp(-2 * Math.PI * fc / Rate);
            double y = 0;
            for (int i = 0; i < d.Length; i++)
            {
                y = a * y + (1 - a) * d[i];
                d[i] = (float)y;
            }
        }

        // ---------------- 播放 ----------------
        /// <summary>按一下键：弹出序列里的下一个音（前一个音立刻收尾，不留回音）。</summary>
        public void Push()
        {
            int midi = Songs[_song][_step % Songs[_song].Length];
            _step++;
            float[] data;
            if (!_notes.TryGetValue(midi, out data)) return;
            lock (_lk)
            {
                foreach (var v in _voices) { v.Cutting = true; }
                _voices.Add(new Voice { Data = data, Pos = 0 });
            }
        }

        /// <summary>从头开始弹。</summary>
        public void Restart() { _step = 0; }

        public void Clear()
        {
            lock (_lk) _voices.Clear();
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int n = count / 4;                     // 立体声 16bit：4 字节一帧
            if (_acc == null || _acc.Length < n) _acc = new float[Math.Max(n, 8192)];
            var acc = _acc;
            Array.Clear(acc, 0, n);
            lock (_lk)
            {
                for (int v = _voices.Count - 1; v >= 0; v--)
                {
                    var vo = _voices[v];
                    int use = Math.Min(vo.Data.Length - vo.Pos, n);
                    for (int i = 0; i < use; i++)
                    {
                        float gain = 1f;
                        if (vo.Cutting)
                        {
                            int c = vo.CutPos + i;
                            gain = c >= CutLen ? 0f : 1f - (float)c / CutLen;
                        }
                        acc[i] += vo.Data[vo.Pos + i] * gain;
                    }
                    vo.Pos += use;
                    if (vo.Cutting) vo.CutPos += use;
                    if (vo.Pos >= vo.Data.Length || (vo.Cutting && vo.CutPos >= CutLen))
                        _voices.RemoveAt(v);
                }
            }
            for (int i = 0; i < n; i++)
            {
                // 硬限幅只做保险，峰值远低于这个数时完全不参与，不会给声音染色
                float x = acc[i];
                if (x > 0.95f) x = 0.95f; else if (x < -0.95f) x = -0.95f;
                short sv = (short)(x * 32767f);
                buffer[offset + i * 4] = (byte)(sv & 0xFF);
                buffer[offset + i * 4 + 1] = (byte)((sv >> 8) & 0xFF);
                buffer[offset + i * 4 + 2] = (byte)(sv & 0xFF);
                buffer[offset + i * 4 + 3] = (byte)((sv >> 8) & 0xFF);
            }
            return count;
        }
    }
}