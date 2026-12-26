using System.Collections.Generic;
using UnityEngine;

namespace S0iRu.DuetAvatarRecorder
{
    internal enum MotionKind { Idle, Thinking, Talking, Listening, Working, Waiting, Wave, Happy, Sad, Sleepy }

    /// <summary>
    /// クリップなしで使える内蔵モーション。
    /// 骨の「向き」を直接決めるので、Tポーズ・Aポーズのどちらのアバターでも同じ姿勢になる。
    /// 動きはすべてループ長の整数分の1の周期なので、最初と最後が必ず一致する。
    /// </summary>
    internal sealed class BuiltinMotion
    {
        sealed class Arm
        {
            public Transform Shoulder, Upper, Lower, Hand;
            public Transform[][] Fingers; // 人差し指〜小指
            public Vector3 PalmLocal;     // 手のひらの向き（手のローカル座標）
            public Vector3 FingerLocal;   // 指先の向き（手のローカル座標）
            public float Side;            // 右=+1、左=-1
        }

        readonly Transform _root;
        readonly Dictionary<HumanBodyBones, Transform> _bones = new Dictionary<HumanBodyBones, Transform>();
        readonly List<Transform> _all = new List<Transform>();
        readonly List<Quaternion> _rest = new List<Quaternion>();
        readonly Vector3 _hipsRest;
        Quaternion _facing = Quaternion.identity; // 体を斜めに向けるときの回転
        readonly Arm _right, _left;

        public BuiltinMotion(Transform root, System.Func<HumanBodyBones, Transform> getBone)
        {
            _root = root;
            for (var b = HumanBodyBones.Hips; b < HumanBodyBones.LastBone; b++)
            {
                Transform t = getBone(b);
                if (t == null) continue;
                _bones[b] = t;
                _all.Add(t);
                _rest.Add(t.localRotation);
            }
            if (Bone(HumanBodyBones.Hips) != null) _hipsRest = Bone(HumanBodyBones.Hips).localPosition;
            _right = MakeArm(true);
            _left = MakeArm(false);
        }

        // 今の体の向き
        Vector3 Right => _facing * _root.right;
        Vector3 Up => _root.up;
        Vector3 Forward => _facing * _root.forward;

        /// <summary>腰から体ごと向きを変える。正で右を向く。</summary>
        void Face(float yaw)
        {
            Transform hips = Bone(HumanBodyBones.Hips);
            if (hips == null) return;
            _facing = Quaternion.AngleAxis(yaw, _root.up);
            Rotate(hips, _root.up, yaw);
        }

        Transform Bone(HumanBodyBones b) => _bones.TryGetValue(b, out Transform t) ? t : null;

        Arm MakeArm(bool right)
        {
            var arm = new Arm
            {
                Side = right ? 1f : -1f,
                Shoulder = Bone(right ? HumanBodyBones.RightShoulder : HumanBodyBones.LeftShoulder),
                Upper = Bone(right ? HumanBodyBones.RightUpperArm : HumanBodyBones.LeftUpperArm),
                Lower = Bone(right ? HumanBodyBones.RightLowerArm : HumanBodyBones.LeftLowerArm),
                Hand = Bone(right ? HumanBodyBones.RightHand : HumanBodyBones.LeftHand),
                Fingers = new Transform[4][],
            };
            HumanBodyBones first = right ? HumanBodyBones.RightIndexProximal : HumanBodyBones.LeftIndexProximal;
            for (int f = 0; f < 4; f++)
                arm.Fingers[f] = new[] { Bone(first + f * 3), Bone(first + f * 3 + 1), Bone(first + f * 3 + 2) };

            if (arm.Lower != null && arm.Hand != null)
            {
                // 元の姿勢では手のひらが下（腕を下ろした姿勢なら内側）を向いている、とみなす
                Vector3 dir = (arm.Hand.position - arm.Lower.position).normalized;
                Vector3 palm = Vector3.ProjectOnPlane(-_root.up, dir);
                if (palm.magnitude < 0.35f) palm = Vector3.ProjectOnPlane(-_root.right * arm.Side, dir);
                arm.PalmLocal = Quaternion.Inverse(arm.Hand.rotation) * palm.normalized;
                Transform middle = arm.Fingers[1][0];
                Vector3 fingers = middle != null ? middle.position - arm.Hand.position : dir;
                arm.FingerLocal = Quaternion.Inverse(arm.Hand.rotation) * fingers.normalized;
            }
            return arm;
        }

        /// <summary>ループ内の位置phase（0〜1）の姿勢にする。loopSecondsは1周の秒数。</summary>
        public void Apply(MotionKind kind, float phase, float loopSeconds)
        {
            _facing = Quaternion.identity;
            for (int i = 0; i < _all.Count; i++) _all[i].localRotation = _rest[i];
            if (Bone(HumanBodyBones.Hips) != null) Bone(HumanBodyBones.Hips).localPosition = _hipsRest;

            float breath = Wave(phase, loopSeconds, 4f, 0f);
            float sway = Wave(phase, loopSeconds, 8f, 0f);
            float drift = Wave(phase, loopSeconds, 8f, 0.31f);

            // 体幹：呼吸とゆれ
            Turn(HumanBodyBones.Spine, 0.4f * breath, 1.4f * drift, 1.1f * sway);
            Turn(HumanBodyBones.Chest, -1.0f * breath, 0f, 0.5f * sway);
            if (_right.Shoulder != null) Rotate(_right.Shoulder, _root.forward, 1.3f * breath);
            if (_left.Shoulder != null) Rotate(_left.Shoulder, _root.forward, -1.3f * breath);

            switch (kind)
            {
                case MotionKind.Thinking:
                {
                    float look = Wave(phase, loopSeconds, 8f, 0.1f);
                    HeadTurn(-5f + 1.5f * breath, 7f + 5f * look, -8f - 1.5f * sway);
                    PoseRestArm(_left, sway, breath);
                    Vector3 upper = Dir(0.15f, -0.80f, 0.58f + 0.015f * breath, 1f);
                    Vector3 lower = Dir(-0.42f, 0.84f, 0.35f + 0.02f * sway, 1f);
                    PoseArm(_right, upper, lower);
                    Curl(_right, 0, 14f, 18f, 10f);
                    Curl(_right, 1, 45f, 55f, 30f);
                    Curl(_right, 2, 52f, 62f, 34f);
                    Curl(_right, 3, 56f, 62f, 34f);
                    break;
                }
                case MotionKind.Talking:
                {
                    float nod = 0.6f * Wave(phase, loopSeconds, 1.6f, 0f) + 0.4f * Wave(phase, loopSeconds, 2.7f, 0.4f);
                    float g1 = 0.65f * Wave(phase, loopSeconds, 2.0f, 0.15f) + 0.35f * Wave(phase, loopSeconds, 3.2f, 0.6f);
                    float g2 = Wave(phase, loopSeconds, 2.7f, 0.5f);
                    HeadTurn(1.5f + 2.6f * nod, 2.5f * drift, 2.5f * Wave(phase, loopSeconds, 4f, 0.2f));
                    PoseRestArm(_left, sway, breath);
                    Vector3 upper = Dir(0.22f, -0.95f, 0.25f + 0.04f * g1, 1f);
                    Vector3 lower = Dir(-0.05f + 0.20f * g2, 0.22f + 0.22f * g1, 0.85f, 1f);
                    PoseArm(_right, upper, lower);
                    for (int f = 0; f < 4; f++) Curl(_right, f, 10f + 3f * f, 14f + 3f * f, 8f);
                    break;
                }
                case MotionKind.Listening:
                {
                    // 少し前に乗り出して首をかしげ、ときどきうなずく
                    float nod = Mathf.Pow(0.5f + 0.5f * Wave(phase, loopSeconds, 2.7f, 0f), 4f);
                    Turn(HumanBodyBones.Spine, 3.5f, 0f, 0f);
                    HeadTurn(-3f + 8f * nod, -3f + 1.5f * drift, 7f + 2f * sway);
                    PoseRestArm(_left, sway, breath);
                    PoseRestArm(_right, sway, breath);
                    break;
                }
                case MotionKind.Working:
                {
                    // 手元を見ながらキーボードを打ち、ときどき画面を見る
                    float glance = Mathf.Pow(0.5f + 0.5f * Wave(phase, loopSeconds, 8f, 0.55f), 3f);
                    // 正面だと指先がカメラを向いて見えないので、体を斜めにして腕と指を見せる
                    Face(-38f);
                    HeadTurn(13f - 9f * glance + 0.8f * breath, 14f + 8f * glance + 2f * Wave(phase, loopSeconds, 4f, 0.1f), 1.5f * sway);
                    PoseTypingArm(_right, phase, loopSeconds, 0f);
                    PoseTypingArm(_left, phase, loopSeconds, 0.37f);
                    break;
                }
                case MotionKind.Waiting:
                {
                    // 胸の前で手のひらを合わせ、首をかしげて返事を待つ
                    float tilt = Wave(phase, loopSeconds, 8f, 0f);
                    HeadTurn(-3f + 1.2f * breath, 2f * drift, 8f * tilt);
                    foreach (Arm arm in new[] { _right, _left })
                    {
                        PlaceHand(arm, 0.055f, -0.30f + 0.012f * breath, 0.56f, Dir(0.45f, -1f, -0.1f, arm.Side));
                        OrientHand(arm, Dir(-0.06f, 0.90f, 0.42f, arm.Side), Dir(-1f, 0f, 0f, arm.Side));
                        for (int f = 0; f < 4; f++) Curl(arm, f, 3f, 5f, 3f);
                    }
                    break;
                }
                case MotionKind.Wave:
                {
                    // 顔の横で手のひらを見せて、ひらひらと振る
                    float w = Wave(phase, loopSeconds, 0.8f, 0f);
                    HeadTurn(-2f + breath, 2f * drift, 6f + 2f * Wave(phase, loopSeconds, 1.6f, 0.1f));
                    PoseRestArm(_left, sway, breath);
                    PlaceHand(_right, 0.40f + 0.02f * w, 0.00f, 0.42f, Dir(0.25f, -1f, -0.1f, 1f));
                    OrientHand(_right, Dir(0.04f + 0.28f * w, 1f, 0.08f, 1f), Forward);
                    for (int f = 0; f < 4; f++) Curl(_right, f, 3f, 5f, 3f);
                    break;
                }
                case MotionKind.Happy:
                {
                    // 胸の前で両手をにぎり、小さく弾む
                    float bounce = Mathf.Abs(Wave(phase, loopSeconds, 1.6f, 0f));
                    Hop(0.045f * bounce);
                    HeadTurn(-5f + 3f * bounce, 2f * drift, 7f * Wave(phase, loopSeconds, 1.6f, 0f));
                    foreach (Arm arm in new[] { _right, _left })
                    {
                        PlaceHand(arm, 0.19f, -0.20f + 0.05f * bounce, 0.44f, Dir(0.6f, -1f, -0.1f, arm.Side));
                        OrientHand(arm, Dir(-0.25f, 1f, 0.25f, arm.Side), Dir(-1f, 0f, -0.35f, arm.Side));
                        for (int f = 0; f < 4; f++) Curl(arm, f, 62f, 80f, 45f);
                    }
                    break;
                }
                case MotionKind.Sad:
                {
                    // 肩を落としてうつむき、ときどき小さく首を振る
                    float shake = Mathf.Pow(0.5f + 0.5f * Wave(phase, loopSeconds, 8f, 0.1f), 3f) * Wave(phase, loopSeconds, 1.6f, 0f);
                    Turn(HumanBodyBones.Spine, 4f, 0f, 0f);
                    if (_right.Shoulder != null) Rotate(_right.Shoulder, Forward, -5f);
                    if (_left.Shoulder != null) Rotate(_left.Shoulder, Forward, 5f);
                    HeadTurn(19f + 1.5f * breath, 5f * shake, 8f + sway);
                    foreach (Arm arm in new[] { _right, _left })
                    {
                        // 胸元で両手を重ねる
                        PlaceHand(arm, 0.13f, -0.34f + 0.008f * breath + (arm == _right ? 0.03f : 0f), 0.34f + (arm == _right ? 0.07f : 0f), Dir(0.5f, -1f, -0.2f, arm.Side));
                        OrientHand(arm, Dir(-1f, 0.55f, 0.05f, arm.Side), Dir(-0.1f, 0f, -1f, arm.Side));
                        for (int f = 0; f < 4; f++) Curl(arm, f, 8f, 14f, 8f);
                    }
                    break;
                }
                case MotionKind.Sleepy:
                {
                    // こくり、こくりと船をこぐ
                    float d = Drowse(phase, loopSeconds);
                    Turn(HumanBodyBones.Spine, 4f * d, 0f, 1.5f * sway);
                    HeadTurn(3f + 17f * d, 2f * drift, 4f + 5f * d);
                    PoseRestArm(_left, sway, breath);
                    PoseRestArm(_right, sway, breath);
                    break;
                }
                default:
                    HeadTurn(0.8f * breath, -0.6f * drift + 2.2f * Wave(phase, loopSeconds, 8f, 0.6f), -1.0f * sway);
                    PoseRestArm(_left, sway, breath);
                    PoseRestArm(_right, sway, breath);
                    break;
            }
        }

        /// <summary>うとうとの深さ（0〜1）。ゆっくり沈み、はっと戻る。</summary>
        static float Drowse(float phase, float loopSeconds)
        {
            float x = Mathf.Repeat(phase * Mathf.Max(1, Mathf.RoundToInt(loopSeconds / 4f)), 1f);
            return x < 0.82f ? Mathf.SmoothStep(0f, 1f, x / 0.82f) : 1f - Mathf.SmoothStep(0f, 1f, (x - 0.82f) / 0.18f);
        }

        /// <summary>うとうとのまぶたの閉じ具合（0〜1）。頭が沈むと閉じ、起きると半分開く。</summary>
        public static float SleepyEyes(float phase, float loopSeconds) => Mathf.Lerp(0.5f, 1f, Mathf.Clamp01(Drowse(phase, loopSeconds) * 1.8f));

        /// <summary>体ごと持ち上げる。高さは腕の長さに対する割合。</summary>
        void Hop(float height)
        {
            Transform hips = Bone(HumanBodyBones.Hips);
            if (hips == null || _right.Upper == null || _right.Lower == null || _right.Hand == null) return;
            float arm = Vector3.Distance(_right.Upper.position, _right.Lower.position) + Vector3.Distance(_right.Lower.position, _right.Hand.position);
            hips.position += Up * (height * arm);
        }

        /// <summary>周期が必ずループ長の整数分の1になる波。</summary>
        static float Wave(float phase, float loopSeconds, float periodSeconds, float offset)
        {
            int cycles = Mathf.Max(1, Mathf.RoundToInt(loopSeconds / periodSeconds));
            return Mathf.Sin(2f * Mathf.PI * (cycles * phase + offset));
        }

        /// <summary>体の外側・上・前の成分から向きを作る。</summary>
        Vector3 Dir(float outward, float up, float forward, float side)
            => (Right * (outward * side) + Up * up + Forward * forward).normalized;

        void PoseRestArm(Arm arm, float sway, float breath)
        {
            PoseArm(arm,
                Dir(0.21f + 0.012f * breath, -1f, -0.02f + 0.015f * sway, arm.Side),
                Dir(0.07f + 0.010f * breath, -1f, 0.19f + 0.025f * sway, arm.Side));
            for (int f = 0; f < 4; f++) Curl(arm, f, 14f + 4f * f, 20f + 3f * f, 12f);
        }

        void PoseTypingArm(Arm arm, float phase, float loopSeconds, float offset)
        {
            // 手はほぼ止めたまま、キーの間を少しだけ行き来する
            float reach = Wave(phase, loopSeconds, 2.0f, offset), hop = Wave(phase, loopSeconds, 0.5f, offset);
            PlaceHand(arm, 0.15f + 0.015f * reach, -0.13f + 0.008f * hop, 0.45f + 0.012f * reach, Dir(0.30f, -1f, -0.4f, arm.Side));
            OrientHand(arm, Dir(-0.15f, -0.22f + 0.04f * hop, 1f, arm.Side), -Up);
            for (int f = 0; f < 4; f++)
            {
                // 指ごとにずらして、1本ずつ叩く
                float key = Mathf.Max(0f, Wave(phase, loopSeconds, 0.5f, offset + 0.29f * f));
                float press = key * key * (0.55f + 0.45f * Wave(phase, loopSeconds, 1.6f, offset + 0.41f * f));
                Curl(arm, f, 2f + 34f * press, 30f + 8f * press, 20f);
            }
        }

        /// <summary>
        /// 手首を、両肩の真ん中から見た位置（外側・上・前）に置く。長さは腕の長さに対する割合なので、
        /// 体型が違っても左右の手の間隔が保たれる。elbowはひじを逃がす向き。
        /// </summary>
        void PlaceHand(Arm arm, float outward, float up, float forward, Vector3 elbow)
        {
            if (arm.Upper == null || arm.Lower == null || arm.Hand == null) return;
            Vector3 from = arm.Upper.position;
            Arm other = arm == _right ? _left : _right;
            Vector3 center = other.Upper != null ? (from + other.Upper.position) * 0.5f : from - Right * Vector3.Dot(from - _root.position, Right);
            float a = Vector3.Distance(from, arm.Lower.position), b = Vector3.Distance(arm.Lower.position, arm.Hand.position), length = a + b;
            if (a < 1e-5f || b < 1e-5f) return;
            Vector3 to = center + (Right * (outward * arm.Side) + Up * up + Forward * forward) * length - from;
            float d = Mathf.Clamp(to.magnitude, Mathf.Abs(a - b) + length * 0.01f, length * 0.995f);
            Vector3 n = to.normalized, pole = Vector3.ProjectOnPlane(elbow, n).normalized;
            float cos = Mathf.Clamp((a * a + d * d - b * b) / (2f * a * d), -1f, 1f);
            Aim(arm.Upper, arm.Lower, n * cos + pole * Mathf.Sqrt(1f - cos * cos));
            Aim(arm.Lower, arm.Hand, from + n * d - arm.Lower.position);
        }

        /// <summary>指先と手のひらの向きを決める。手首だけがねじれないよう、ひねりの半分は前腕で受ける。</summary>
        static void OrientHand(Arm arm, Vector3 fingers, Vector3 palm)
        {
            if (arm.Lower == null || arm.Hand == null) return;
            Quaternion target = Quaternion.LookRotation(fingers, palm) * Quaternion.Inverse(Quaternion.LookRotation(arm.FingerLocal, arm.PalmLocal));
            Quaternion delta = target * Quaternion.Inverse(arm.Hand.rotation);
            Vector3 axis = (arm.Hand.position - arm.Lower.position).normalized;
            float twist = 2f * Mathf.Atan2(delta.x * axis.x + delta.y * axis.y + delta.z * axis.z, delta.w) * Mathf.Rad2Deg;
            Rotate(arm.Lower, axis, Mathf.DeltaAngle(0f, twist) * 0.5f);
            arm.Hand.rotation = target;
        }

        static void PoseArm(Arm arm, Vector3 upperDir, Vector3 lowerDir)
        {
            Aim(arm.Upper, arm.Lower, upperDir);
            Aim(arm.Lower, arm.Hand, lowerDir);
        }

        static void Aim(Transform bone, Transform child, Vector3 dir)
        {
            if (bone == null || child == null) return;
            Vector3 current = child.position - bone.position;
            if (current.magnitude < 1e-5f) return;
            bone.rotation = Quaternion.FromToRotation(current, dir) * bone.rotation;
        }

        static void Curl(Arm arm, int finger, float a0, float a1, float a2)
        {
            Transform[] j = arm.Fingers[finger];
            if (arm.Hand == null || j[0] == null || j[1] == null) return;
            Vector3 palm = arm.Hand.rotation * arm.PalmLocal;
            Vector3 axis = Vector3.Cross(j[1].position - j[0].position, palm);
            if (axis.magnitude < 1e-6f) return;
            axis = axis.normalized;
            Rotate(j[0], axis, a0);
            Rotate(j[1], axis, a1);
            if (j[2] != null) Rotate(j[2], axis, a2);
        }

        /// <summary>前に倒す・右を向く・左に傾ける、を正とする角度で回す。</summary>
        void Turn(HumanBodyBones bone, float pitch, float yaw, float roll)
        {
            Transform t = Bone(bone);
            if (t == null) return;
            Rotate(t, Right, pitch);
            Rotate(t, Up, yaw);
            Rotate(t, Forward, roll);
        }

        void HeadTurn(float pitch, float yaw, float roll)
        {
            float neck = Bone(HumanBodyBones.Neck) != null ? 0.35f : 0f;
            Turn(HumanBodyBones.Neck, pitch * neck, yaw * neck, roll * neck);
            Turn(HumanBodyBones.Head, pitch * (1f - neck), yaw * (1f - neck), roll * (1f - neck));
        }

        static void Rotate(Transform t, Vector3 axis, float degrees)
            => t.rotation = Quaternion.AngleAxis(degrees, axis) * t.rotation;
    }

    /// <summary>まばたきと口の動きの時間割。乱数の種を固定し、毎回同じ結果になる。</summary>
    internal sealed class FaceTimeline
    {
        const float Close = 0.07f, Hold = 0.05f, Open = 0.12f;
        readonly List<float> _blinks = new List<float>();
        readonly int[] _mouth;
        readonly float[] _amount;
        readonly float _loop;

        /// <summary>口の形の数（あ・え・い・お・う）。</summary>
        public const int Vowels = 5;

        /// <param name="mouthRate">口を開け閉めする回数（1秒あたり）。</param>
        public FaceTimeline(float loopSeconds, int seed, float mouthRate)
        {
            _loop = loopSeconds;
            var rng = new System.Random(seed);
            for (float t = 0.8f + (float)rng.NextDouble(); t < loopSeconds - 0.5f; t += 2.4f + 2.6f * (float)rng.NextDouble())
                _blinks.Add(t);

            int n = Mathf.Max(1, Mathf.RoundToInt(loopSeconds * mouthRate));
            _mouth = new int[n];
            _amount = new float[n];
            int untilPause = 5 + rng.Next(7);
            for (int i = 0; i < n; i++)
            {
                _mouth[i] = rng.Next(Vowels);
                _amount[i] = 0.45f + 0.4f * (float)rng.NextDouble();
                if (--untilPause > 0) continue;
                _amount[i] = 0f; // 息つぎ
                if (untilPause <= -1) untilPause = 6 + rng.Next(8);
            }
        }

        /// <summary>まばたきの強さ（0〜1）。</summary>
        public float Blink(float t)
        {
            foreach (float s in _blinks)
            {
                float d = t - s;
                if (d < 0f || d > Close + Hold + Open) continue;
                if (d < Close) return d / Close;
                if (d < Close + Hold) return 1f;
                return 1f - (d - Close - Hold) / Open;
            }
            return 0f;
        }

        /// <summary>今の口の形と開き具合（0〜1）。区切りでは必ず0になる。</summary>
        public float Mouth(float t, out int vowel)
        {
            float x = Mathf.Repeat(t / _loop, 1f) * _mouth.Length;
            int i = Mathf.Min(_mouth.Length - 1, (int)x);
            vowel = _mouth[i];
            return _amount[i] * Mathf.Sin(Mathf.PI * Mathf.Clamp01(x - i));
        }
    }
}
