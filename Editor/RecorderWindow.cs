using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace S0iRu.AvatarLoopRecorder
{
    internal sealed class RecorderWindow : EditorWindow
    {
        [Serializable]
        sealed class Item
        {
            public RecorderRow row = new RecorderRow();
            public AnimationClip clip;
        }

        static readonly string[] KindLabels = { "待機", "考え中", "返事中" };

        [SerializeField] GameObject avatar;
        [SerializeField] List<Item> items;
        [SerializeField] Framing framing = Framing.全身;
        [SerializeField] int width = 720, height = 1280, fps = 30;
        [SerializeField] float seconds = 8f, yaw;
        [SerializeField] bool savePng, showDetails;
        Vector2 _scroll;

        [MenuItem("Tools/S0iRu/Avatar Loop Recorder")]
        static void Open() => GetWindow<RecorderWindow>("Avatar Loop Recorder").minSize = new Vector2(420, 360);

        void OnEnable()
        {
            if (items == null || items.Count == 0) items = new List<Item>
            {
                NewItem("idle", MotionKind.Idle, false),
                NewItem("thinking", MotionKind.Thinking, false),
                NewItem("talking", MotionKind.Talking, true),
            };
            if (avatar == null) avatar = GuessAvatar();
        }

        static Item NewItem(string name, MotionKind kind, bool mouth)
            => new Item { row = new RecorderRow { fileName = name, kind = kind, mouth = mouth } };

        static GameObject GuessAvatar()
        {
            if (Selection.activeGameObject != null)
                for (Transform t = Selection.activeGameObject.transform; t != null; t = t.parent)
                    if (t.gameObject.scene.IsValid() && AvatarInfo.IsAvatar(t.gameObject)) return t.gameObject;
            foreach (Animator a in FindObjectsOfType<Animator>())
                if (AvatarInfo.IsAvatar(a.gameObject)) return a.gameObject;
            return null;
        }

        void OnInspectorUpdate() => Repaint();

        void OnGUI()
        {
            bool busy = RecorderSession.Busy || EditorApplication.isPlayingOrWillChangePlaymode;
            using (new EditorGUI.DisabledScope(busy))
            {
                _scroll = EditorGUILayout.BeginScrollView(_scroll);
                avatar = (GameObject)EditorGUILayout.ObjectField("アバター", avatar, typeof(GameObject), true);
                framing = (Framing)EditorGUILayout.EnumPopup("写す範囲", framing);
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("撮るもの（モーションが空なら内蔵の動き）", EditorStyles.boldLabel);
                int remove = -1;
                for (int i = 0; i < items.Count; i++) if (DrawItem(items[i])) remove = i;
                if (remove >= 0) items.RemoveAt(remove);
                if (GUILayout.Button("＋ 追加", GUILayout.Width(80))) items.Add(NewItem("motion" + (items.Count + 1), MotionKind.Idle, false));

                EditorGUILayout.Space();
                showDetails = EditorGUILayout.Foldout(showDetails, "細かい設定", true);
                if (showDetails)
                {
                    width = EditorGUILayout.IntSlider("横（px）", width, 128, 2160) / 2 * 2;
                    height = EditorGUILayout.IntSlider("縦（px）", height, 128, 2160) / 2 * 2;
                    fps = EditorGUILayout.IntPopup("fps", fps, new[] { "24", "30", "60" }, new[] { 24, 30, 60 });
                    seconds = EditorGUILayout.Slider("長さの目安（秒）", seconds, 3f, 30f);
                    yaw = EditorGUILayout.Slider("カメラの向き（度）", yaw, -90f, 90f);
                    savePng = EditorGUILayout.Toggle("連番PNGも残す", savePng);
                }
                EditorGUILayout.EndScrollView();
            }

            string problem = busy ? null : Validate();
            if (problem != null) EditorGUILayout.HelpBox(problem, MessageType.Warning);
            if (RecorderSession.Status != "") EditorGUILayout.LabelField(RecorderSession.Status);
            using (new EditorGUI.DisabledScope(busy || problem != null))
                if (GUILayout.Button("撮る", GUILayout.Height(36))) { Shoot(); GUIUtility.ExitGUI(); }
        }

        /// <summary>1行描く。削除が押されたらtrue。</summary>
        static bool DrawItem(Item item)
        {
            RecorderRow r = item.row;
            bool removed;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    r.enabled = EditorGUILayout.Toggle(r.enabled, GUILayout.Width(16));
                    r.fileName = EditorGUILayout.TextField(r.fileName, GUILayout.Width(100));
                    using (new EditorGUI.DisabledScope(item.clip != null))
                        r.kind = (MotionKind)EditorGUILayout.Popup((int)r.kind, KindLabels, GUILayout.Width(70));
                    item.clip = (AnimationClip)EditorGUILayout.ObjectField(item.clip, typeof(AnimationClip), false);
                    removed = GUILayout.Button("×", GUILayout.Width(22));
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    r.blink = EditorGUILayout.ToggleLeft("まばたき", r.blink, GUILayout.Width(80));
                    r.mouth = EditorGUILayout.ToggleLeft("口パク", r.mouth, GUILayout.Width(80));
                }
            }
            return removed;
        }

        string Validate()
        {
            if (avatar == null) return "シーンに置いたアバターを入れてください。";
            if (!avatar.scene.IsValid() || EditorUtility.IsPersistent(avatar)) return "Projectの中のものではなく、シーンに置いたアバターを入れてください。";
            var animator = avatar.GetComponent<Animator>();
            if (animator == null || animator.avatar == null || !animator.avatar.isHuman) return "Humanoidのアバターを入れてください（Animatorが付いた一番上のオブジェクト）。";
            if (EditorUtility.scriptCompilationFailed) return "スクリプトのエラーがあるので再生モードに入れません。コンソールの赤いエラーを直してください。";
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Item i in items)
            {
                if (!i.row.enabled) continue;
                string n = i.row.fileName;
                if (string.IsNullOrWhiteSpace(n) || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "ファイル名に使えない文字があります：" + n;
                if (!names.Add(n)) return "同じファイル名があります：" + n;
                if (i.clip != null && !i.clip.isHumanMotion) return i.clip.name + " はHumanoid用のモーションではありません。FBXならRigをHumanoidにしてください。";
            }
            return names.Count == 0 ? "撮るものにチェックを入れてください。" : null;
        }

        void Shoot()
        {
            string project = Path.GetDirectoryName(Application.dataPath);
            string safe = string.Join("_", avatar.name.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');
            var job = new RecorderJob
            {
                framing = framing, width = width, height = height, fps = fps, seconds = seconds, yaw = yaw, savePng = savePng,
                outputFolder = Path.Combine(project, "AvatarVideos", safe + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")),
            };
            job.SetAvatar(avatar);
            foreach (Item i in items)
            {
                i.row.clipId = i.clip == null ? "" : GlobalObjectId.GetGlobalObjectIdSlow(i.clip).ToString();
                job.rows.Add(i.row);
            }
            RecorderSession.Start(job);
        }
    }
}
