using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace S0iRu.AvatarLoopRecorder
{
    /// <summary>
    /// 再生モード中の撮影。
    /// 時間を固定の刻みで進めるので、描画が重くてもコマ落ちしない。
    /// 流れ：待つ → 全モーションを1周ずつ動かして写る範囲を測る → 1本ずつ助走して撮る。
    /// </summary>
    internal sealed class RecorderRunner : IDisposable
    {
        const float Fov = 20f;
        const int MeasureSize = 256;
        const float SettleSeconds = 0.5f, WarmupSeconds = 3f, FadeSeconds = 0.3f, MeasureInterval = 0.1f;

        enum Stage { Settle, Measure, Record }

        // PlayerLoopに差し込む処理の目印
        struct EarlyStep { }
        struct LateStep { }
        struct RenderStep { }

        readonly RecorderJob _job;
        readonly GameObject _avatar;
        readonly Action<string> _status;
        readonly Action<List<string>, List<string>, string> _finish;
        readonly int _subSteps, _stepRate;
        List<RecorderRow> _rows; // 測るときは全部の行、撮るときはチェックした行
        readonly List<string> _files = new List<string>();
        readonly List<string> _warnings = new List<string>();

        bool _installed, _done;
        Stage _stage = Stage.Settle;
        int _rowIndex, _step;

        // アバター
        Animator _animator;
        BuiltinMotion _builtin;
        SkinnedMeshRenderer _blinkMesh, _mouthMesh;
        int _blinkIndex = -1;
        int[] _mouthIndices;
        float _blinkBase;
        float[] _mouthBase;

        // カメラ
        Camera _camera;
        RenderTexture _rt, _measureRt;
        Texture2D _read, _measureRead;
        Color32[] _black, _white, _out;
        Vector3 _wideCenter, _camRight, _camUp, _camForward;
        float _wideHeight;
        Rect _bounds;
        bool _hasBounds;
        readonly int[] _rowMin = new int[MeasureSize], _rowMax = new int[MeasureSize]; // 高さごとの左右の端

        // いま動かしているモーション
        RecorderRow _row;
        ClipMotion _clip;
        FaceTimeline _face;
        int _loopFrames, _warmupSteps;
        float _loopSeconds, _clipSpeed;
        LoopAssembler _assembler;
        VideoWriter _writer;
        bool _pngFallback;

        public RecorderRunner(RecorderJob job, GameObject avatar, Action<string> status, Action<List<string>, List<string>, string> finish)
        {
            _job = job;
            _avatar = avatar;
            _status = status;
            _finish = finish;
            // 揺れものを細かく計算するため、内部は60fps以上で進める
            _subSteps = Mathf.Max(1, Mathf.CeilToInt(60f / job.fps));
            _stepRate = job.fps * _subSteps;
            // 一部だけ撮り直しても前の動画と位置がそろうよう、撮らない行も含めて大きさを測る
            _rows = job.rows.FindAll(r => r.enabled || string.IsNullOrEmpty(r.clipId));
        }

        // ---- PlayerLoop ----

        public void Install()
        {
            // アバターにコントローラーが付いていると、待っている間に姿勢が変わるので先に外す
            var animator = _avatar.GetComponent<Animator>();
            if (animator != null) animator.runtimeAnimatorController = null;
            Time.timeScale = 1f;
            Time.captureDeltaTime = 1f / _stepRate;
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            // 姿勢を決める → Animator・制約・PhysBoneなどが動く → 顔を決める → メッシュ更新 → 撮る
            Insert(ref loop, typeof(Update), null, true, typeof(EarlyStep), () => Guard(Early));
            Insert(ref loop, typeof(PreLateUpdate), null, false, typeof(LateStep), () => Guard(Late));
            Insert(ref loop, typeof(PostLateUpdate), typeof(PostLateUpdate.FinishFrameRendering), false, typeof(RenderStep), () => Guard(Render));
            PlayerLoop.SetPlayerLoop(loop);
            _installed = true;
        }

        /// <summary>phaseの中のbeforeの直前に入れる。beforeがなければ先頭か末尾に入れる。</summary>
        static void Insert(ref PlayerLoopSystem root, Type phase, Type before, bool first, Type marker, PlayerLoopSystem.UpdateFunction fn)
        {
            PlayerLoopSystem[] phases = root.subSystemList;
            for (int i = 0; i < phases.Length; i++)
            {
                if (phases[i].type != phase) continue;
                var list = new List<PlayerLoopSystem>(phases[i].subSystemList ?? new PlayerLoopSystem[0]);
                int at = first ? 0 : list.Count;
                if (before != null)
                {
                    int found = list.FindIndex(s => s.type == before);
                    if (found >= 0) at = found;
                }
                list.Insert(at, new PlayerLoopSystem { type = marker, updateDelegate = fn });
                phases[i].subSystemList = list.ToArray();
                return;
            }
            throw new InvalidOperationException("PlayerLoopに " + phase.Name + " が見つかりません");
        }

        static void RemoveSteps()
        {
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            PlayerLoopSystem[] phases = loop.subSystemList;
            for (int i = 0; i < phases.Length; i++)
            {
                if (phases[i].subSystemList == null) continue;
                var list = new List<PlayerLoopSystem>(phases[i].subSystemList);
                list.RemoveAll(s => s.type == typeof(EarlyStep) || s.type == typeof(LateStep) || s.type == typeof(RenderStep));
                phases[i].subSystemList = list.ToArray();
            }
            PlayerLoop.SetPlayerLoop(loop);
        }

        void Guard(Action action)
        {
            if (_done) return;
            try { action(); }
            catch (Exception e)
            {
                Debug.LogException(e);
                Complete(e.Message);
            }
        }

        void Complete(string error)
        {
            if (_done) return;
            _done = true;
            _finish(_files, _warnings, error);
        }

        // ---- 1ステップごとの処理 ----

        void Early()
        {
            if (_stage == Stage.Settle)
            {
                if (_step < _stepRate * SettleSeconds) return;
                Setup();
                _stage = Stage.Measure;
                BeginRow(0);
            }
            float t = LoopTime();
            RestoreFace();
            if (_clip != null) _clip.Apply(t * _clipSpeed);
            else _builtin.Apply(_row.kind, t / _loopSeconds, _loopSeconds);
        }

        void Late()
        {
            if (_stage != Stage.Settle) ApplyFace(LoopTime());
        }

        void Render()
        {
            int step = _step++;
            if (_stage == Stage.Measure)
            {
                if (step % Mathf.Max(1, Mathf.RoundToInt(_stepRate * MeasureInterval)) == 0) Measure();
                if (_step < _loopFrames * _subSteps) return;
                if (_rowIndex + 1 < _rows.Count) { BeginRow(_rowIndex + 1); return; }
                PlaceCamera();
                _rows = _job.rows.FindAll(r => r.enabled);
                _stage = Stage.Record;
                BeginRow(0);
            }
            else if (_stage == Stage.Record)
            {
                int s = step - _warmupSteps;
                if (s < 0 || s % _subSteps != 0) return;
                int frame = s / _subSteps;
                Capture(frame);
                if (frame + 1 >= _assembler.CaptureCount) EndRow();
            }
        }

        /// <summary>ループ内の時刻。助走はループの整数倍なので、撮り始めは必ず0秒になる。</summary>
        float LoopTime() => _step % (_loopFrames * _subSteps) / (float)_stepRate;

        // ---- 準備 ----

        void Setup()
        {
            _animator = _avatar.GetComponent<Animator>();
            if (_animator == null || _animator.avatar == null || !_animator.isHuman)
                throw new InvalidOperationException("アバターがHumanoidではありません。FBXのRigをHumanoidにしてください。");

            _animator.enabled = true;
            _animator.runtimeAnimatorController = null;
            _animator.applyRootMotion = false;
            _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            _animator.updateMode = AnimatorUpdateMode.Normal;
            _builtin = new BuiltinMotion(_avatar.transform, _animator.GetBoneTransform);

            foreach (SkinnedMeshRenderer r in _avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                r.updateWhenOffscreen = true;
                r.forceMatrixRecalculationPerRender = true;
            }
            HideOthers();
            EnsureLight();

            AvatarInfo.FindBlink(_avatar, out _blinkMesh, out _blinkIndex);
            if (_blinkIndex >= 0) _blinkBase = _blinkMesh.GetBlendShapeWeight(_blinkIndex);
            else if (_rows.Exists(r => r.enabled && r.blink)) _warnings.Add("まばたきのシェイプキーが見つからないので、まばたきなしで撮りました。");
            _mouthIndices = AvatarInfo.FindMouth(_avatar, out _mouthMesh);
            if (_mouthIndices != null) _mouthBase = Array.ConvertAll(_mouthIndices, i => _mouthMesh.GetBlendShapeWeight(i));
            else if (_rows.Exists(r => r.enabled && r.mouth)) _warnings.Add("口のシェイプキーが見つからないので、口パクなしで撮りました。");

            CreateCamera();
        }

        void HideOthers()
        {
            Transform root = _avatar.transform;
            foreach (Renderer r in UnityEngine.Object.FindObjectsOfType<Renderer>())
                if (!r.transform.IsChildOf(root)) r.forceRenderingOff = true;
            foreach (Terrain t in UnityEngine.Object.FindObjectsOfType<Terrain>()) t.enabled = false;
            foreach (Canvas c in UnityEngine.Object.FindObjectsOfType<Canvas>())
                if (!c.transform.IsChildOf(root)) c.enabled = false;
        }

        void EnsureLight()
        {
            foreach (Light l in UnityEngine.Object.FindObjectsOfType<Light>())
                if (l.isActiveAndEnabled && l.intensity > 0f) return;
            var light = new GameObject("AvatarLoopRecorder Light").AddComponent<Light>();
            light.type = LightType.Directional;
            light.transform.rotation = Quaternion.LookRotation(-_avatar.transform.forward * 0.7f - _avatar.transform.up * 0.6f + _avatar.transform.right * 0.3f);
            _warnings.Add("シーンにライトがなかったので、正面から光を足しました。");
        }

        void CreateCamera()
        {
            Transform root = _avatar.transform;
            _camera = new GameObject("AvatarLoopRecorder Camera").AddComponent<Camera>();
            _camera.enabled = false;
            _camera.clearFlags = CameraClearFlags.SolidColor;
            _camera.nearClipPlane = 0.05f;
            _camera.allowHDR = false;
            _camera.allowMSAA = true;
            _camera.useOcclusionCulling = false;
            _camera.stereoTargetEye = StereoTargetEyeMask.None;

            _camUp = root.up;
            _camForward = -(Quaternion.AngleAxis(_job.yaw, _camUp) * root.forward);
            _camRight = Vector3.Cross(_camUp, _camForward).normalized;

            // 頭と足の骨から身長を見積もり、その約2倍の範囲で写る大きさを測る。
            // 遠くから測ると、前に出した手が撮るときより小さく写るので、撮るときと近い位置から広い画角で測る
            Transform head = _animator.GetBoneTransform(HumanBodyBones.Head);
            Transform foot = _animator.GetBoneTransform(HumanBodyBones.LeftFoot);
            float bottom = Mathf.Min(0f, Up(foot.position));
            float tall = Mathf.Max(0.2f, (Up(head.position) - bottom) * 1.25f);
            _wideHeight = tall * 1.9f;
            float low = bottom;
            if (_job.framing != Framing.全身) low = Mathf.Max(bottom, Up(LowBone().position));
            float top = bottom + tall;
            _wideCenter = root.position + _camUp * ((low + top) * 0.5f);

            _measureRt = NewTarget(MeasureSize, MeasureSize, 1);
            _measureRead = NewReadback(MeasureSize, MeasureSize);
            _rt = NewTarget(_job.width, _job.height, 8);
            _read = NewReadback(_job.width, _job.height);
            Aim(_wideCenter, _wideHeight, _measureRt, DistanceFor((top - low) * 1.1f));
        }

        /// <summary>写す範囲の下の端にする骨。</summary>
        Transform LowBone()
        {
            Transform low = _animator.GetBoneTransform(_job.framing == Framing.上半身 ? HumanBodyBones.Hips : HumanBodyBones.Chest);
            return low != null ? low : _animator.GetBoneTransform(HumanBodyBones.Spine);
        }

        static float DistanceFor(float viewHeight) => viewHeight * 0.5f / Mathf.Tan(Fov * 0.5f * Mathf.Deg2Rad);

        float Up(Vector3 world) => Vector3.Dot(world - _avatar.transform.position, _avatar.transform.up);

        static RenderTexture NewTarget(int w, int h, int msaa)
        {
            RenderTextureReadWrite rw = QualitySettings.activeColorSpace == ColorSpace.Linear
                ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Default;
            var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32, rw) { antiAliasing = msaa };
            rt.Create();
            return rt;
        }

        static Texture2D NewReadback(int w, int h) => new Texture2D(w, h, TextureFormat.RGBA32, false);

        void Aim(Vector3 center, float viewHeight, RenderTexture target, float distance)
        {
            _camera.fieldOfView = 2f * Mathf.Atan(viewHeight * 0.5f / distance) * Mathf.Rad2Deg;
            _camera.targetTexture = target;
            _camera.aspect = target.width / (float)target.height;
            _camera.farClipPlane = distance + viewHeight * 4f + 10f;
            _camera.transform.SetPositionAndRotation(center - _camForward * distance, Quaternion.LookRotation(_camForward, _camUp));
        }

        // ---- 写る範囲 ----

        void Measure()
        {
            Shoot(_measureRt, _measureRead, ref _black, ref _white, ref _out);
            if (!FrameProcessor.FindBounds(_out, MeasureSize, MeasureSize, 24, out int x0, out int y0, out int x1, out int y1)) return;
            float k = _wideHeight / MeasureSize, half = MeasureSize * 0.5f;
            Rect r = Rect.MinMaxRect((x0 - half) * k, (y0 - half) * k, (x1 - half) * k, (y1 - half) * k);
            _bounds = _hasBounds
                ? Rect.MinMaxRect(Mathf.Min(_bounds.xMin, r.xMin), Mathf.Min(_bounds.yMin, r.yMin),
                                  Mathf.Max(_bounds.xMax, r.xMax), Mathf.Max(_bounds.yMax, r.yMax))
                : r;
            if (!_hasBounds)
                for (int y = 0; y < MeasureSize; y++) { _rowMin[y] = MeasureSize; _rowMax[y] = -1; }
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    if (_out[y * MeasureSize + x].a < 24) continue;
                    if (x < _rowMin[y]) _rowMin[y] = x;
                    if (x > _rowMax[y]) _rowMax[y] = x;
                }
            _hasBounds = true;
        }

        /// <summary>高さbottom〜topに写るものの左右の端。</summary>
        void Extent(float bottom, float top, out float left, out float right)
        {
            float k = _wideHeight / MeasureSize, half = MeasureSize * 0.5f;
            int min = MeasureSize, max = -1;
            for (int y = Mathf.Max(0, Mathf.FloorToInt(bottom / k + half)); y < Mathf.Min(MeasureSize, Mathf.CeilToInt(top / k + half)); y++)
            {
                min = Mathf.Min(min, _rowMin[y]);
                max = Mathf.Max(max, _rowMax[y]);
            }
            left = (min - half) * k;
            right = (max + 1 - half) * k;
        }

        /// <summary>全モーションで同じ位置にカメラを置く。動画を切り替えても体の位置がずれない。</summary>
        void PlaceCamera()
        {
            if (!_hasBounds)
                throw new InvalidOperationException("アバターが写りませんでした。アバターの表示がオンになっているか確かめてください。");
            float aspect = _job.width / (float)_job.height;
            float x, y, h;
            if (_job.framing == Framing.全身)
            {
                h = Mathf.Max(_bounds.height, _bounds.width / aspect) * 1.08f;
                x = _bounds.center.x;
                y = _bounds.center.y;
            }
            else
            {
                Transform low = LowBone();
                Transform head = _animator.GetBoneTransform(HumanBodyBones.Head);
                float bottom = Vector3.Dot(low.position - _wideCenter, _camUp);
                h = (_bounds.yMax - bottom) * 1.05f;
                x = Vector3.Dot(head.position - _wideCenter, _camRight);
                float top = bottom + h, max = h * 1.4f;
                // 広がった髪や腕が横で切れるときは、中心をずらし、足りなければ下へ少し広げる
                for (int i = 0; i < 8; i++)
                {
                    Extent(top - h, top, out float left, out float right);
                    if (right <= left) break;
                    float need = (right - left) * 1.06f, w = h * aspect;
                    if (need > w && h < max) { h = Mathf.Min(max, need / aspect); continue; }
                    x = need > w ? (left + right) * 0.5f : Mathf.Clamp(x, right + need * 0.028f - w * 0.5f, left - need * 0.028f + w * 0.5f);
                    break;
                }
                y = top - h * 0.5f;
            }
            Aim(_wideCenter + _camRight * x + _camUp * y, h, _rt, DistanceFor(h));
        }

        // ---- 撮影 ----

        void BeginRow(int index)
        {
            EndMotion();
            _rowIndex = index;
            _row = _rows[index];
            _step = 0;

            float wanted;
            AnimationClip clip = _row.LoadClip();
            if (clip != null)
            {
                _clip = new ClipMotion(_animator, clip);
                wanted = _clip.Length * (_clip.Still ? Mathf.Max(1f, _job.seconds) : Mathf.Max(1, Mathf.RoundToInt(_job.seconds / _clip.Length)));
            }
            else
            {
                if (!string.IsNullOrEmpty(_row.clipId)) throw new InvalidOperationException(_row.fileName + " のモーションを読み込めませんでした。");
                wanted = _job.seconds;
            }
            _loopFrames = Mathf.Max(_job.fps, Mathf.RoundToInt(wanted * _job.fps));
            _loopSeconds = _loopFrames / (float)_job.fps;
            _clipSpeed = wanted / _loopSeconds; // コマ数に合わせたごくわずかな調整
            _face = new FaceTimeline(_loopSeconds, 100 + index, _job.mouthRate);

            _status((_stage == Stage.Record ? "撮影中：" : "大きさを確認中：") + _row.fileName + "（" + (index + 1) + "/" + _rows.Count + "）");
            if (_stage != Stage.Record) return;

            int loopSteps = _loopFrames * _subSteps;
            _warmupSteps = loopSteps * Mathf.CeilToInt(WarmupSeconds * _stepRate / loopSteps);
            _assembler = new LoopAssembler(_loopFrames, Mathf.RoundToInt(FadeSeconds * _job.fps), _job.width, _job.height);
            _writer = new VideoWriter(_job.outputFolder, _row.fileName, _job.width, _job.height, _job.fps, !_pngFallback, _job.savePng || _pngFallback);
        }

        void EndMotion()
        {
            _clip?.Dispose();
            _clip = null;
            _writer?.Dispose();
            _writer = null;
        }

        void Shoot(RenderTexture rt, Texture2D read, ref Color32[] black, ref Color32[] white, ref Color32[] result)
        {
            black = Grab(rt, read, Color.black);
            white = Grab(rt, read, Color.white);
            if (result == null || result.Length != black.Length) result = new Color32[black.Length];
            FrameProcessor.Combine(black, white, result, rt.width, rt.height);
        }

        Color32[] Grab(RenderTexture rt, Texture2D read, Color background)
        {
            _camera.backgroundColor = background;
            _camera.Render();
            RenderTexture old = RenderTexture.active;
            RenderTexture.active = rt;
            read.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
            RenderTexture.active = old;
            return read.GetPixels32();
        }

        void Capture(int frame)
        {
            Shoot(_rt, _read, ref _black, ref _white, ref _out);
            if (!_assembler.Push(frame, _out)) return;
            FrameProcessor.BleedColor(_out, _job.width, _job.height);
            _writer.Add(_out);
        }

        void EndRow()
        {
            string webm = _writer.Finish();
            if (webm == null && !_pngFallback)
            {
                // 動画の書き出しが使えない環境では、連番PNGで撮り直す
                _warnings.Add("WebMを書き出せなかったので、連番PNGで保存しました。理由：" + _writer.Error);
                _pngFallback = true;
                BeginRow(_rowIndex);
                return;
            }
            if (webm != null) _files.Add(webm);
            if (_writer.PngFolder != null) _files.Add(_writer.PngFolder);
            if (_rowIndex + 1 < _rows.Count) BeginRow(_rowIndex + 1);
            else Complete(null);
        }

        // ---- 顔 ----

        void RestoreFace()
        {
            if (_blinkIndex >= 0) _blinkMesh.SetBlendShapeWeight(_blinkIndex, _blinkBase);
            if (_mouthIndices == null) return;
            for (int i = 0; i < _mouthIndices.Length; i++) _mouthMesh.SetBlendShapeWeight(_mouthIndices[i], _mouthBase[i]);
        }

        void ApplyFace(float t)
        {
            if (_row.blink && _blinkIndex >= 0) Raise(_blinkMesh, _blinkIndex, 100f *
                (_clip == null && _row.kind == MotionKind.Sleepy ? BuiltinMotion.SleepyEyes(t / _loopSeconds, _loopSeconds) : _face.Blink(t)));
            if (!_row.mouth || _mouthIndices == null) return;
            float open = _face.Mouth(t, out int vowel);
            Raise(_mouthMesh, _mouthIndices[vowel], 100f * open);
        }

        /// <summary>クリップがつけた表情を消さないよう、大きいほうを残す。</summary>
        static void Raise(SkinnedMeshRenderer mesh, int index, float weight)
            => mesh.SetBlendShapeWeight(index, Mathf.Max(weight, mesh.GetBlendShapeWeight(index)));

        // ---- 後片付け ----

        public void Dispose()
        {
            _done = true;
            EndMotion();
            if (_installed) { RemoveSteps(); _installed = false; }
            Time.captureDeltaTime = 0f;
            if (_camera != null) { _camera.targetTexture = null; UnityEngine.Object.Destroy(_camera.gameObject); }
            foreach (UnityEngine.Object o in new UnityEngine.Object[] { _rt, _measureRt, _read, _measureRead })
                if (o != null) UnityEngine.Object.Destroy(o);
        }
    }
}
