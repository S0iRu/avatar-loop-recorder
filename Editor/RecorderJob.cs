using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace S0iRu.AvatarLoopRecorder
{
    internal enum Framing { 全身, 上半身, バストアップ }

    [Serializable]
    internal sealed class RecorderRow
    {
        public bool enabled = true;
        public string fileName = "idle";
        public MotionKind kind = MotionKind.Idle;
        public string clipId = "";   // 空なら内蔵モーション
        public bool blink = true;
        public bool mouth;

        public AnimationClip LoadClip()
        {
            if (string.IsNullOrEmpty(clipId) || !GlobalObjectId.TryParse(clipId, out GlobalObjectId id)) return null;
            return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) as AnimationClip;
        }
    }

    /// <summary>1回の撮影の設定。再生モードに入ると変数が消えるので、JSONにして渡す。</summary>
    [Serializable]
    internal sealed class RecorderJob
    {
        public const float DefaultMouthRate = 5f;

        public string scenePath;
        public string[] avatarNames;   // シーン直下からアバターまでの名前
        public int[] avatarNths;       // 同じ名前が並ぶときの何番目か
        public Framing framing = Framing.バストアップ;
        public int width = 960, height = 960, fps = 30;
        public float seconds = 8f;
        public float yaw;
        public float mouthRate = DefaultMouthRate;
        public bool savePng;
        public string outputFolder;
        public List<RecorderRow> rows = new List<RecorderRow>();

        public void SetAvatar(GameObject avatar)
        {
            var names = new List<string>();
            var nths = new List<int>();
            for (Transform t = avatar.transform; t != null; t = t.parent)
            {
                int nth = 0;
                foreach (Transform s in Siblings(t))
                {
                    if (s == t) break;
                    if (s.name == t.name) nth++;
                }
                names.Insert(0, t.name);
                nths.Insert(0, nth);
            }
            scenePath = avatar.scene.path;
            avatarNames = names.ToArray();
            avatarNths = nths.ToArray();
        }

        static IEnumerable<Transform> Siblings(Transform t)
        {
            if (t.parent != null) { foreach (Transform c in t.parent) yield return c; yield break; }
            foreach (GameObject g in t.gameObject.scene.GetRootGameObjects()) yield return g.transform;
        }

        /// <summary>
        /// 開いているシーンの一番上のオブジェクト。Awakeの前はシーンが「読み込み中」の扱いで
        /// GetRootGameObjectsを使えないので、オブジェクトのほうから集める。
        /// </summary>
        public static List<GameObject> LoadedRoots()
        {
            var roots = new List<GameObject>();
            foreach (Transform t in Resources.FindObjectsOfTypeAll<Transform>())
            {
                if (t.parent != null || EditorUtility.IsPersistent(t)) continue;
                Scene s = t.gameObject.scene;
                if (s.IsValid() && !EditorSceneManager.IsPreviewScene(s)) roots.Add(t.gameObject);
            }
            roots.Sort((a, b) => a.transform.GetSiblingIndex().CompareTo(b.transform.GetSiblingIndex()));
            return roots;
        }

        GameObject FindAvatar(List<Transform> level)
        {
            Transform found = null;
            for (int i = 0; i < avatarNames.Length; i++)
            {
                found = null;
                int nth = avatarNths[i];
                foreach (Transform t in level)
                    if (t.name == avatarNames[i] && nth-- == 0) { found = t; break; }
                if (found == null) return null;
                level.Clear();
                foreach (Transform c in found) level.Add(c);
            }
            return found != null ? found.gameObject : null;
        }

        public GameObject FindAvatarInLoadedScenes()
        {
            if (avatarNames == null) return null;
            var scenes = new List<Scene>();
            var levels = new List<List<Transform>>();
            foreach (GameObject g in LoadedRoots())
            {
                int i = scenes.IndexOf(g.scene);
                if (i < 0) { i = scenes.Count; scenes.Add(g.scene); levels.Add(new List<Transform>()); }
                levels[i].Add(g.transform);
            }
            // 再生モードではシーンのパスが変わることがあるので、同じパスになければ全部のシーンから探す
            foreach (bool anyScene in new[] { false, true })
                for (int i = 0; i < scenes.Count; i++)
                {
                    if (!anyScene && scenes[i].path != scenePath) continue;
                    GameObject g = FindAvatar(new List<Transform>(levels[i]));
                    if (g != null) return g;
                }
            return null;
        }
    }

    /// <summary>VRChat SDKの設定を読む。SDKがなくてもコンパイルできるよう、名前で探す。</summary>
    internal static class AvatarInfo
    {
        const string DescriptorName = "VRCAvatarDescriptor";
        static readonly string[] BlinkNames = { "vrc.blink", "blink", "まばたき", "eye_blink", "eyeblink", "eye_close", "eyes_closed" };
        static readonly string[] VisemeFallback = { "vrc.v_aa", "vrc.v_e", "vrc.v_ih", "vrc.v_oh", "vrc.v_ou" };
        static readonly string[] JapaneseFallback = { "あ", "え", "い", "お", "う" };

        public static Component GetDescriptor(GameObject avatar)
        {
            foreach (MonoBehaviour c in avatar.GetComponents<MonoBehaviour>())
                if (c != null && c.GetType().Name == DescriptorName) return c;
            return null;
        }

        public static bool IsAvatar(GameObject go)
        {
            if (GetDescriptor(go) != null) return true;
            var a = go.GetComponent<Animator>();
            return a != null && a.isHuman;
        }

        static object Field(object target, string name)
            => target == null ? null : target.GetType().GetField(name)?.GetValue(target);

        static bool Valid(SkinnedMeshRenderer r, int index)
            => r != null && r.sharedMesh != null && index >= 0 && index < r.sharedMesh.blendShapeCount;

        static string _blinkName;

        /// <summary>アバターが処理される前に、設定されているまばたきのシェイプキー名を覚えておく。</summary>
        public static void RememberBlink(GameObject avatar)
            => _blinkName = DescriptorBlink(avatar, out SkinnedMeshRenderer r, out int i) ? r.sharedMesh.GetBlendShapeName(i) : null;

        /// <summary>
        /// Descriptorのまばたき設定。表情ツールはまぶたの設定を「なし」に変えることがあり、
        /// そのとき残っている番号は別のシェイプキーを指すので使わない。
        /// </summary>
        static bool DescriptorBlink(GameObject avatar, out SkinnedMeshRenderer renderer, out int index)
        {
            object eye = Field(GetDescriptor(avatar), "customEyeLookSettings");
            renderer = Field(eye, "eyelidsSkinnedMesh") as SkinnedMeshRenderer;
            var ids = Field(eye, "eyelidsBlendshapes") as int[];
            index = ids != null && ids.Length > 0 ? ids[0] : -1;
            return Field(eye, "eyelidType")?.ToString() == "Blendshapes" && Valid(renderer, index);
        }

        /// <summary>まばたきのシェイプキー。見つからなければindexは-1。</summary>
        public static void FindBlink(GameObject avatar, out SkinnedMeshRenderer renderer, out int index)
        {
            if (DescriptorBlink(avatar, out renderer, out index)) return;
            var names = new List<string>(BlinkNames);
            if (!string.IsNullOrEmpty(_blinkName)) names.Insert(0, _blinkName);
            FindByName(avatar, names.ToArray(), out renderer, out index);
        }

        /// <summary>口のシェイプキー（あ・え・い・お・う の順）。見つからなければnull。</summary>
        public static int[] FindMouth(GameObject avatar, out SkinnedMeshRenderer renderer)
        {
            Component d = GetDescriptor(avatar);
            renderer = Field(d, "VisemeSkinnedMesh") as SkinnedMeshRenderer;
            var names = Field(d, "VisemeBlendShapes") as string[];
            if (renderer != null && renderer.sharedMesh != null && names != null && names.Length >= 15)
            {
                var r = new int[FaceTimeline.Vowels];
                bool ok = true;
                for (int i = 0; i < r.Length; i++) // SDKの並び：10=aa 11=E 12=ih 13=oh 14=ou
                {
                    r[i] = string.IsNullOrEmpty(names[10 + i]) ? -1 : renderer.sharedMesh.GetBlendShapeIndex(names[10 + i]);
                    ok &= r[i] >= 0;
                }
                if (ok) return r;
            }
            foreach (string[] set in new[] { VisemeFallback, JapaneseFallback })
            {
                FindByName(avatar, new[] { set[0] }, out renderer, out int first);
                if (first < 0) continue;
                var r = new int[set.Length];
                for (int i = 0; i < r.Length; i++)
                {
                    r[i] = IndexIgnoreCase(renderer.sharedMesh, set[i]);
                    if (r[i] < 0) r[i] = first;
                }
                return r;
            }
            renderer = null;
            return null;
        }

        static void FindByName(GameObject avatar, string[] names, out SkinnedMeshRenderer renderer, out int index)
        {
            foreach (string n in names)
                foreach (SkinnedMeshRenderer r in avatar.GetComponentsInChildren<SkinnedMeshRenderer>())
                {
                    if (r.sharedMesh == null) continue;
                    index = IndexIgnoreCase(r.sharedMesh, n);
                    if (index >= 0) { renderer = r; return; }
                }
            renderer = null;
            index = -1;
        }

        static int IndexIgnoreCase(Mesh mesh, string name)
        {
            for (int i = 0; i < mesh.blendShapeCount; i++)
                if (string.Equals(mesh.GetBlendShapeName(i), name, StringComparison.OrdinalIgnoreCase)) return i;
            // Avatar Optimizerは「AAO_Merged_元の名前_番号」に変えることがある
            for (int i = 0; i < mesh.blendShapeCount; i++)
                if (mesh.GetBlendShapeName(i).StartsWith("AAO_Merged_" + name + "_", StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
    }
}
