using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace S0iRu.AvatarLoopRecorder
{
    /// <summary>再生モードへの出入りを受け持つ。撮影の中身はRecorderRunner。</summary>
    [InitializeOnLoad]
    internal static class RecorderSession
    {
        const string JobKey = "AvatarLoopRecorder.Job";
        const string ResultKey = "AvatarLoopRecorder.Result";
        const string ErrorKey = "AvatarLoopRecorder.Error";
        const string WarningKey = "AvatarLoopRecorder.Warning";

        static RecorderRunner _runner;
        static GameObject _avatar;
        static bool _oldRunInBackground;

        public static string Status { get; private set; } = "";
        public static bool Busy => SessionState.GetString(JobKey, "") != "";

        static RecorderSession()
        {
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            EditorApplication.pauseStateChanged += state =>
            {
                // コンソールの「Error Pause」などで止まっても撮影を続ける
                if (_runner != null && state == PauseState.Paused) EditorApplication.isPaused = false;
            };
        }

        public static void Start(RecorderJob job)
        {
            SessionState.SetString(JobKey, JsonUtility.ToJson(job));
            SessionState.EraseString(ResultKey);
            SessionState.EraseString(ErrorKey);
            SessionState.EraseString(WarningKey);
            Status = "再生モードに入っています";
            EditorApplication.EnterPlaymode();
            EditorApplication.delayCall += () =>
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode) return;
                SessionState.EraseString(JobKey);
                Status = "";
                EditorUtility.DisplayDialog("アバター動画", "再生モードに入れませんでした。コンソールの赤いエラーを直してから、もう一度押してください。", "OK");
            };
        }

        static RecorderJob LoadJob()
        {
            string json = SessionState.GetString(JobKey, "");
            return json == "" ? null : JsonUtility.FromJson<RecorderJob>(json);
        }

        static void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (!Busy) return;
            switch (state)
            {
                case PlayModeStateChange.EnteredPlayMode: Begin(); break;
                case PlayModeStateChange.ExitingPlayMode:
                    if (_runner != null) Finish(null, null, "途中で再生モードが終わったので、撮影をやめました。");
                    break;
                case PlayModeStateChange.EnteredEditMode: ShowResult(); break;
            }
        }

        static void Begin()
        {
            RecorderJob job = LoadJob();
            GameObject avatar = _avatar != null ? _avatar : job.FindAvatarInLoadedScenes();
            _avatar = null;
            _oldRunInBackground = Application.runInBackground;
            Application.runInBackground = true;
            if (avatar == null) { Finish(null, null, "再生モードでアバターが見つかりませんでした。"); return; }
            // 再生モードに入ってから現れたものも片付ける
            ScenePrep.Clean(avatar);
            try
            {
                _runner = new RecorderRunner(job, avatar, s => Status = s, Finish);
                _runner.Install();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                Finish(null, null, e.Message);
            }
        }

        static void Finish(List<string> files, List<string> warnings, string error)
        {
            RecorderRunner runner = _runner;
            _runner = null;
            runner?.Dispose();
            Application.runInBackground = _oldRunInBackground;
            SessionState.SetString(ResultKey, files == null ? "" : string.Join("\n", files));
            SessionState.SetString(ErrorKey, error ?? "");
            SessionState.SetString(WarningKey, warnings == null ? "" : string.Join("\n", warnings));
            if (EditorApplication.isPlaying) EditorApplication.ExitPlaymode();
        }

        static void ShowResult()
        {
            string files = SessionState.GetString(ResultKey, ""), error = SessionState.GetString(ErrorKey, ""),
                warning = SessionState.GetString(WarningKey, "");
            SessionState.EraseString(JobKey);
            Status = error != "" ? "失敗：" + error : "できました";
            EditorApplication.delayCall += () =>
            {
                if (files != "") Debug.Log("[アバター動画] 書き出しました\n" + files);
                const string title = "Avatar Loop Recorder";
                string message = error != "" ? "撮影に失敗しました。\n" + error : "できました。";
                if (files == "") { EditorUtility.DisplayDialog(title, message, "閉じる"); return; }
                string[] list = files.Split('\n');
                int videos = Array.FindAll(list, f => f.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)).Length;
                message += "\n\n" + (videos > 0 ? videos + "個の動画" : list.Length + "個の連番PNG") + (error != "" ? "は保存できています。" : "を保存しました。") + "\n保存先：" + Path.GetDirectoryName(list[0]);
                if (warning != "") message += "\n\n" + warning;
                // フォルダーを先に開くと、このダイアログが後ろに隠れることがある
                if (EditorUtility.DisplayDialog(title, message, "フォルダーを開く", "閉じる")) EditorUtility.RevealInFinder(list[0]);
            };
        }

        /// <summary>
        /// 再生モード用に複製されたシーンだけを片付ける。元のシーンは変わらない。
        /// Modular AvatarなどはAwakeでアバターを処理する。IProcessSceneWithReportは再生モードではAwakeの後に
        /// 呼ばれて間に合わないので、Awakeより前に呼ばれるBeforeSceneLoadを使う。
        /// </summary>
        internal static class ScenePrep
        {
            [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
            static void BeforeAwake()
            {
                if (!Busy) return;
                GameObject avatar = LoadJob().FindAvatarInLoadedScenes();
                if (avatar == null) return;
                _avatar = avatar;
                AvatarInfo.RememberBlink(avatar);
                Clean(avatar);
            }

            public static void Clean(GameObject avatar)
            {
                for (Transform t = avatar.transform; t != null; t = t.parent) t.gameObject.SetActive(true);
                foreach (GameObject root in RecorderJob.LoadedRoots()) CleanRoot(root, avatar.transform);
            }

            static void CleanRoot(GameObject root, Transform avatar)
            {
                foreach (MonoBehaviour c in root.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    // 再生モードでアバターを動かすツールは、このツールの動きと取り合いになる
                    if (c == null) continue;
                    string n = c.GetType().Name;
                    if (n == "GestureManager" || n == "LyumaAv3Emulator" || n == "LyumaAv3Runtime")
                        UnityEngine.Object.DestroyImmediate(c);
                }
                foreach (Animator a in root.GetComponentsInChildren<Animator>(true))
                {
                    Transform t = a.transform;
                    if (t.IsChildOf(avatar) || avatar.IsChildOf(t)) continue;
                    if (AvatarInfo.IsAvatar(a.gameObject)) a.gameObject.SetActive(false);
                }
            }
        }
    }
}
