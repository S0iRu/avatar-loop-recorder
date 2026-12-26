using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace S0iRu.DuetAvatarRecorder
{
    /// <summary>
    /// Humanoidのクリップを再生する。最初と最後の姿勢が合わないクリップは、
    /// 終わりの部分を始まりに重ねて、つながるようにする。
    /// </summary>
    internal sealed class ClipMotion : IDisposable
    {
        readonly PlayableGraph _graph;
        readonly AnimationMixerPlayable _mixer;
        readonly AnimationClipPlayable _tail, _main;
        readonly float _blend;

        /// <summary>1周の秒数。</summary>
        public float Length { get; }

        public ClipMotion(Animator animator, AnimationClip clip)
        {
            bool still = clip.length < 0.5f; // ほぼ静止ポーズのクリップ
            _blend = still || IsClosed(clip) ? 0f : Mathf.Min(0.6f, clip.length * 0.25f);
            Length = still ? 1f : clip.length - _blend;
            Still = still;

            _graph = PlayableGraph.Create("DuetAvatarRecorder");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            _mixer = AnimationMixerPlayable.Create(_graph, 2);
            _tail = AnimationClipPlayable.Create(_graph, clip);
            _main = AnimationClipPlayable.Create(_graph, clip);
            _graph.Connect(_tail, 0, _mixer, 0);
            _graph.Connect(_main, 0, _mixer, 1);
            AnimationPlayableOutput.Create(_graph, "Body", animator).SetSourcePlayable(_mixer);
            _graph.Play();
        }

        public bool Still { get; }

        public void Apply(float time)
        {
            float t = Still ? 0f : Mathf.Repeat(time, Length);
            float w = 1f;
            if (_blend > 0f && t < _blend) w = Mathf.SmoothStep(0f, 1f, t / _blend);
            _tail.SetTime(Length + Mathf.Min(t, _blend));
            _main.SetTime(t);
            _mixer.SetInputWeight(0, 1f - w);
            _mixer.SetInputWeight(1, w);
            _graph.Evaluate(0f);
        }

        /// <summary>最初と最後の姿勢が同じクリップか。</summary>
        static bool IsClosed(AnimationClip clip)
        {
            foreach (EditorCurveBinding b in AnimationUtility.GetCurveBindings(clip))
            {
                // 体の移動と向きは撮影では使わない
                if (b.propertyName.StartsWith("RootT.x") || b.propertyName.StartsWith("RootT.z") ||
                    b.propertyName.StartsWith("RootQ") || b.propertyName.StartsWith("Motion")) continue;
                if (b.type != typeof(Animator)) continue;
                AnimationCurve c = AnimationUtility.GetEditorCurve(clip, b);
                if (c != null && Mathf.Abs(c.Evaluate(0f) - c.Evaluate(clip.length)) > 0.03f) return false;
            }
            return true;
        }

        public void Dispose()
        {
            if (_graph.IsValid()) _graph.Destroy();
        }
    }
}
