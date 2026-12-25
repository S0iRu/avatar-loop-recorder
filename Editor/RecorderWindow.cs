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

        static readonly string[] KindLabels = { "待機", "考え中", "返事中", "聞いている", "作業中", "確認待ち", "手を振る", "喜ぶ", "しょんぼり", "うとうと" };
        const string FolderKey = "S0iRu.AvatarLoopRecorder.OutputFolder";

        [SerializeField] GameObject avatar;
        [SerializeField] List<Item> items;
        [SerializeField] Framing range = Framing.バストアップ;
        [SerializeField] int sizeX = 960, sizeY = 960, fps = 30;
        [SerializeField] float seconds = 8f, yaw, mouthRate = RecorderJob.DefaultMouthRate;
        [SerializeField] bool hasNewKinds, hasGestures; // 前の版から開いたままの画面にも、増えた行を足すための目印
        [SerializeField] bool savePng, showDetails;
        string _folder;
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
            if (!hasNewKinds)
            {
                AddMissing("listening", MotionKind.Listening);
                AddMissing("working", MotionKind.Working);
                AddMissing("waiting", MotionKind.Waiting);
                hasNewKinds = true;
            }
            if (!hasGestures)
            {
                AddMissing("wave", MotionKind.Wave);
                AddMissing("happy", MotionKind.Happy);
                AddMissing("sad", MotionKind.Sad);
                AddMissing("sleepy", MotionKind.Sleepy);
                hasGestures = true;
            }
            if (avatar == null) avatar = GuessAvatar();
            _folder = EditorPrefs.GetString(FolderKey, DefaultFolder);
        }

        /// <summary>初期の保存先。プロジェクトを重くしないよう、Unityの外（ユーザーのビデオフォルダー）にする。</summary>
        static string DefaultFolder
        {
            get
            {
                string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                if (string.IsNullOrEmpty(videos)) videos = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(videos, "Avatar Loop Recorder");
            }
        }

        /// <summary>写す範囲に合う動画の大きさ。どれも画素数はほぼ同じ。</summary>
        static Vector2Int SizeFor(Framing f)
            => f == Framing.全身 ? new Vector2Int(720, 1280) : f == Framing.上半身 ? new Vector2Int(816, 1088) : new Vector2Int(960, 960);

        void AddMissing(string name, MotionKind kind)
        {
            if (!items.Exists(i => i.row.kind == kind || string.Equals(i.row.fileName, name, StringComparison.OrdinalIgnoreCase)))
                items.Add(NewItem(name, kind, false));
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
                using (var change = new EditorGUI.ChangeCheckScope())
                {
                    range = (Framing)EditorGUILayout.EnumPopup("写す範囲", range);
                    if (change.changed) { Vector2Int s = SizeFor(range); sizeX = s.x; sizeY = s.y; }
                }
                DrawFolder();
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
                    sizeX = EditorGUILayout.IntSlider("横（px）", sizeX, 128, 2160) / 2 * 2;
                    sizeY = EditorGUILayout.IntSlider("縦（px）", sizeY, 128, 2160) / 2 * 2;
                    fps = EditorGUILayout.IntPopup("fps", fps, new[] { "24", "30", "60" }, new[] { 24, 30, 60 });
                    seconds = EditorGUILayout.Slider("長さの目安（秒）", seconds, 3f, 30f);
                    mouthRate = EditorGUILayout.Slider(new GUIContent("口パクの速さ（回/秒）", "1秒に口を開け閉めする回数。小さいほどゆっくり"), mouthRate, 1.5f, 10f);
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

        void DrawFolder()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                using (var change = new EditorGUI.ChangeCheckScope())
                {
                    _folder = EditorGUILayout.TextField(new GUIContent("保存先", "この中に「アバター名_日時」のフォルダーを作ります"), _folder);
                    if (change.changed) EditorPrefs.SetString(FolderKey, _folder);
                }
                if (!GUILayout.Button("選ぶ", GUILayout.Width(44))) return;
                string start = Directory.Exists(_folder) ? _folder : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                string picked = EditorUtility.OpenFolderPanel("動画の保存先", start, "");
                if (!string.IsNullOrEmpty(picked))
                {
                    _folder = Path.GetFullPath(picked);
                    EditorPrefs.SetString(FolderKey, _folder);
                    GUI.FocusControl(null);
                }
                GUIUtility.ExitGUI();
            }
        }

        /// <summary>保存先が使えないときの理由。使えればnull。</summary>
        static string FolderProblem(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return "保存先を選んでください。";
            string full;
            try
            {
                if (!Path.IsPathRooted(folder)) return "保存先は、ドライブ名から始まる場所にしてください。";
                full = Path.GetFullPath(folder);
            }
            catch (Exception) { return "保存先に使えない文字があります。"; }
            if (!Directory.Exists(Path.GetPathRoot(full))) return "保存先のドライブが見つかりません：" + Path.GetPathRoot(full);
            string project = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));
            foreach (string inside in new[] { "Assets", "Packages", "Library", "Temp" })
                if ((full.TrimEnd('/', '\\') + Path.DirectorySeparatorChar).StartsWith(
                        Path.Combine(project, inside) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return "プロジェクトの" + inside + "の中には保存できません。別の場所を選んでください。";
            return null;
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
                        r.kind = (MotionKind)EditorGUILayout.Popup((int)r.kind, KindLabels, GUILayout.Width(78));
                    Rect field = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight, GUILayout.MinWidth(60));
                    item.clip = (AnimationClip)EditorGUI.ObjectField(field, item.clip, typeof(AnimationClip), false);
                    // 空の欄は「None」と出て、入れないと撮れないように見える
                    if (item.clip == null && Event.current.type == EventType.Repaint)
                    {
                        field.width -= 20f;
                        EditorStyles.textField.Draw(field, new GUIContent("内蔵の動き（空のままでOK）"), false, false, false, false);
                    }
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
            string folderProblem = FolderProblem(_folder);
            if (folderProblem != null) return folderProblem;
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
            string safe = string.Join("_", avatar.name.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');
            var job = new RecorderJob
            {
                framing = range, width = sizeX, height = sizeY, fps = fps, seconds = seconds, yaw = yaw, mouthRate = mouthRate, savePng = savePng,
                outputFolder = Path.Combine(Path.GetFullPath(_folder), safe + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")),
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
