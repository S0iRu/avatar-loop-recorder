using System;
using System.Threading.Tasks;
using UnityEngine;

namespace S0iRu.AvatarLoopRecorder
{
    /// <summary>
    /// 画素の計算だけを行うクラス。
    /// 同じ瞬間を黒背景と白背景で2回描き、その差から透明度を求める。
    /// シェーダーがアルファに何を書くかに左右されないので、どのシェーダーでも同じ方法で抜ける。
    /// </summary>
    internal static class FrameProcessor
    {
        const int Block = 16;

        /// <summary>黒背景と白背景の画像から、透過画像（ストレートアルファ）を作る。</summary>
        /// <remarks>
        /// ブラウザはsRGBの値のまま合成するので、ここもsRGBの値のまま計算する。
        /// こうすると、黒と白のどちらの背景に重ねてもUnityでの見た目と一致する。
        /// </remarks>
        public static void Combine(Color32[] black, Color32[] white, Color32[] dst, int width, int height)
        {
            Parallel.For(0, height, y =>
            {
                int end = (y + 1) * width;
                for (int i = y * width; i < end; i++)
                {
                    Color32 b = black[i], w = white[i];
                    int diff = (w.r - b.r) + (w.g - b.g) + (w.b - b.b);
                    int a = 255 - Mathf.Clamp((diff + 1) / 3, 0, 255);
                    // 加算の光は差からの透明度だけでは暗くなるので、色を表せる濃さまで上げる
                    a = Math.Max(a, Math.Max(b.r, Math.Max(b.g, b.b)));
                    if (a <= 2) { dst[i] = new Color32(0, 0, 0, 0); continue; }
                    if (a >= 253) { dst[i] = new Color32(b.r, b.g, b.b, 255); continue; }
                    dst[i] = new Color32(Unmultiply(b.r, a), Unmultiply(b.g, a), Unmultiply(b.b, a), (byte)a);
                }
            });
        }

        static byte Unmultiply(int c, int a)
        {
            int v = (c * 255 + a / 2) / a;
            return (byte)(v > 255 ? 255 : v);
        }

        /// <summary>2枚の透過画像を混ぜる。weight=0でfrom、1でto。結果はfromに書き込む。</summary>
        public static void CrossFade(Color32[] from, Color32[] to, float weight, int width, int height)
        {
            Parallel.For(0, height, y =>
            {
                int end = (y + 1) * width;
                for (int i = y * width; i < end; i++)
                {
                    Color32 p = from[i], q = to[i];
                    float pa = p.a * (1f - weight), qa = q.a * weight;
                    float a = pa + qa;
                    if (a < 0.5f) { from[i] = new Color32(0, 0, 0, 0); continue; }
                    from[i] = new Color32(
                        ToByte((p.r * pa + q.r * qa) / a),
                        ToByte((p.g * pa + q.g * qa) / a),
                        ToByte((p.b * pa + q.b * qa) / a),
                        ToByte(a));
                }
            });
        }

        static byte ToByte(float v) => (byte)Mathf.Clamp((int)(v + 0.5f), 0, 255);

        /// <summary>
        /// 透明な部分のRGBを近くの色で埋める。
        /// 動画は色を間引いて保存するため、黒のままだと輪郭に黒ずみが出る。
        /// </summary>
        public static void BleedColor(Color32[] px, int width, int height)
        {
            int bw = (width + Block - 1) / Block, bh = (height + Block - 1) / Block;
            var avg = new Color32[bw * bh]; // a=1なら色あり
            Parallel.For(0, bh, by =>
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    long r = 0, g = 0, b = 0, sum = 0;
                    int y1 = Math.Min(height, (by + 1) * Block), x1 = Math.Min(width, (bx + 1) * Block);
                    for (int y = by * Block; y < y1; y++)
                        for (int x = bx * Block; x < x1; x++)
                        {
                            Color32 c = px[y * width + x];
                            r += c.r * c.a; g += c.g * c.a; b += c.b * c.a; sum += c.a;
                        }
                    if (sum > 0)
                        avg[by * bw + bx] = new Color32((byte)(r / sum), (byte)(g / sum), (byte)(b / sum), 1);
                }
            });
            Parallel.For(0, bh, by =>
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    Color32 fill = avg[by * bw + bx];
                    if (fill.a == 0)
                    {
                        int r = 0, g = 0, b = 0, n = 0;
                        for (int ny = Math.Max(0, by - 1); ny <= Math.Min(bh - 1, by + 1); ny++)
                            for (int nx = Math.Max(0, bx - 1); nx <= Math.Min(bw - 1, bx + 1); nx++)
                            {
                                Color32 c = avg[ny * bw + nx];
                                if (c.a == 0) continue;
                                r += c.r; g += c.g; b += c.b; n++;
                            }
                        if (n > 0) fill = new Color32((byte)(r / n), (byte)(g / n), (byte)(b / n), 1);
                    }
                    int y1 = Math.Min(height, (by + 1) * Block), x1 = Math.Min(width, (bx + 1) * Block);
                    for (int y = by * Block; y < y1; y++)
                        for (int x = bx * Block; x < x1; x++)
                        {
                            int i = y * width + x;
                            byte a = px[i].a;
                            if (a < 8) px[i] = new Color32(fill.r, fill.g, fill.b, a);
                        }
                }
            });
        }

        /// <summary>見えている部分の範囲を返す（画素、右端と上端は含まない）。何もなければfalse。</summary>
        public static bool FindBounds(Color32[] px, int width, int height, byte threshold,
            out int minX, out int minY, out int maxX, out int maxY)
        {
            minX = width; minY = height; maxX = 0; maxY = 0;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    if (px[y * width + x].a < threshold) continue;
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x + 1 > maxX) maxX = x + 1;
                    if (y + 1 > maxY) maxY = y + 1;
                }
            return maxX > minX;
        }
    }

    /// <summary>
    /// つなぎ目のないループを組み立てる。
    /// 1周分より少し長く撮り、余った分を先頭の数コマと混ぜて、髪や服のわずかなずれをならす。
    /// </summary>
    internal sealed class LoopAssembler
    {
        readonly int _loop, _fade, _w, _h;
        readonly Color32[][] _head;

        public LoopAssembler(int loopFrames, int fadeFrames, int width, int height)
        {
            _loop = loopFrames;
            _fade = Mathf.Clamp(fadeFrames, 0, loopFrames / 3);
            _w = width; _h = height;
            _head = new Color32[_fade][];
        }

        /// <summary>撮る必要のあるコマ数。</summary>
        public int CaptureCount => _loop + _fade;

        /// <summary>撮った順に渡す。書き出すコマならtrueを返し、中身は仕上げ済みになる。</summary>
        public bool Push(int index, Color32[] frame)
        {
            if (index < _fade)
            {
                _head[index] = (Color32[])frame.Clone();
                return false;
            }
            if (index >= _loop)
            {
                int j = index - _loop;
                FrameProcessor.CrossFade(frame, _head[j], (j + 1f) / (_fade + 1f), _w, _h);
            }
            return true;
        }
    }
}
