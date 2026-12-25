using System;
using System.IO;
using UnityEditor;
using UnityEditor.Media;
using UnityEngine;

namespace S0iRu.AvatarLoopRecorder
{
    /// <summary>透過WebM（VP8）を書き出す。Unityに入っているエンコーダーを使うので、追加のソフトはいらない。</summary>
    internal sealed class VideoWriter : IDisposable
    {
        readonly Texture2D _tex;
        readonly string _webm, _pngDir;
        MediaEncoder _encoder;
        int _count;

        /// <summary>動画の書き出しに失敗したときの理由。成功していればnull。</summary>
        public string Error { get; private set; }

        public VideoWriter(string folder, string name, int width, int height, int fps, bool video, bool png)
        {
            Directory.CreateDirectory(folder);
            _tex = new Texture2D(width, height, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            if (png)
            {
                _pngDir = Path.Combine(folder, name + "_png");
                Directory.CreateDirectory(_pngDir);
            }
            if (!video) return;
            _webm = Path.Combine(folder, name + ".webm");
            var attr = new VideoTrackAttributes
            {
                frameRate = new MediaRational(fps),
                width = (uint)width,
                height = (uint)height,
                includeAlpha = true,
                bitRateMode = VideoBitrateMode.High,
            };
            try { _encoder = new MediaEncoder(_webm, attr); }
            catch (Exception e) { Error = e.Message; }
        }

        public void Add(Color32[] frame)
        {
            _tex.SetPixels32(frame);
            _tex.Apply(false);
            if (_pngDir != null)
                File.WriteAllBytes(Path.Combine(_pngDir, _count.ToString("D4") + ".png"), _tex.EncodeToPNG());
            if (_encoder != null && Error == null)
            {
                try { if (!_encoder.AddFrame(_tex)) Error = "AddFrameが失敗しました"; }
                catch (Exception e) { Error = e.Message; }
            }
            _count++;
        }

        /// <summary>書き出しを終える。動画ができていればそのパス、なければnullを返す。</summary>
        public string Finish()
        {
            CloseEncoder();
            if (_webm == null) return null;
            if (Error == null && (!File.Exists(_webm) || new FileInfo(_webm).Length < 512)) Error = "動画ファイルが空でした";
            return Error == null ? _webm : null;
        }

        public string PngFolder => _pngDir;

        void CloseEncoder()
        {
            if (_encoder == null) return;
            try { _encoder.Dispose(); }
            catch (Exception e) { if (Error == null) Error = e.Message; }
            _encoder = null;
        }

        public void Dispose()
        {
            CloseEncoder();
            if (_tex != null) UnityEngine.Object.DestroyImmediate(_tex);
        }
    }
}
