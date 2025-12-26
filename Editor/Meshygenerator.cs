// Assets/Editor/MeshyGenerator.cs
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Networking;

public static class MeshyGenerator
{
    [Serializable]
    private class MeshyCreateRequest
    {
        public string mode = "preview";
        public string prompt;
        public string art_style = "realistic";
        public bool should_remesh = true;
    }

    [Serializable]
    private class MeshyCreateResponse
    {
        public string result;   // task_id
    }

    [Serializable]
    private class MeshyModelUrls
    {
        public string glb;
        public string fbx;
    }

    [Serializable]
    private class MeshyTaskStatus
    {
        public string status;   // SUCCEEDED / FAILED / PROCESSING
        public MeshyModelUrls model_urls;
        public string task_error;
    }

    private const string BaseUrl = "https://api.meshy.ai";

    public static async Task<GameObject> GenerateAndInstantiateFbxAsync(
        string meshyApiKey,
        string prompt,
        Action<string> log,
        int pollSeconds = 5)
    {
        if (string.IsNullOrWhiteSpace(meshyApiKey)) throw new Exception("Meshy APIキーが未設定です。");
        if (string.IsNullOrWhiteSpace(prompt)) throw new Exception("Meshyプロンプトが空です。");

        log?.Invoke("🧊 Meshy: 3Dモデル生成タスク作成中...");

        // ① create task
        var createReq = new MeshyCreateRequest { prompt = prompt };
        string createJson = JsonUtility.ToJson(createReq);

        using var req = new UnityWebRequest($"{BaseUrl}/openapi/v2/text-to-3d", "POST");
        req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(createJson));
        req.downloadHandler = new DownloadHandlerBuffer();
        req.SetRequestHeader("Content-Type", "application/json");
        req.SetRequestHeader("Authorization", "Bearer " + meshyApiKey);

        await SendAsync(req);

        if (req.result != UnityWebRequest.Result.Success)
            throw new Exception("Create Error: " + req.error + "\n" + req.downloadHandler.text);

        var createRes = JsonUtility.FromJson<MeshyCreateResponse>(req.downloadHandler.text);
        if (createRes == null || string.IsNullOrEmpty(createRes.result))
            throw new Exception("Create Response不正: " + req.downloadHandler.text);

        string taskId = createRes.result;
        log?.Invoke($"✅ Meshy: Task Created: {taskId}");

        // ② poll status
        string statusUrl = $"{BaseUrl}/openapi/v2/text-to-3d/{taskId}";
        MeshyTaskStatus task = null;

        while (true)
        {
            using var sreq = UnityWebRequest.Get(statusUrl);
            sreq.downloadHandler = new DownloadHandlerBuffer();
            sreq.SetRequestHeader("Authorization", "Bearer " + meshyApiKey);

            await SendAsync(sreq);

            if (sreq.result != UnityWebRequest.Result.Success)
                throw new Exception("Status Error: " + sreq.error + "\n" + sreq.downloadHandler.text);

            task = JsonUtility.FromJson<MeshyTaskStatus>(sreq.downloadHandler.text);
            if (task == null)
                throw new Exception("Status Response不正: " + sreq.downloadHandler.text);

            if (task.status == "SUCCEEDED")
            {
                log?.Invoke("✅ Meshy: タスク完了！");
                break;
            }
            if (task.status == "FAILED")
                throw new Exception("Meshy タスク失敗: " + task.task_error);

            log?.Invoke("⏳ Meshy: 処理中... status=" + task.status);
            await Task.Delay(pollSeconds * 1000);
        }

        if (task.model_urls == null || string.IsNullOrEmpty(task.model_urls.fbx))
            throw new Exception("FBX URLがありません。Meshy側でFBX出力が有効か確認してください。");

        string fbxUrl = task.model_urls.fbx;
        log?.Invoke("⬇ Meshy: FBX ダウンロード中...");

        // ③ download fbx
        byte[] fbxBytes;
        using (var dreq = UnityWebRequest.Get(fbxUrl))
        {
            dreq.downloadHandler = new DownloadHandlerBuffer();
            await SendAsync(dreq);
            if (dreq.result != UnityWebRequest.Result.Success)
                throw new Exception("FBX ダウンロード失敗: " + dreq.error);

            fbxBytes = dreq.downloadHandler.data;
        }

        // ④ save under Assets/MeshyModels/
        string dirAbs = Path.Combine(Application.dataPath, "MeshyModels");
        if (!Directory.Exists(dirAbs)) Directory.CreateDirectory(dirAbs);

        string fileName = "MeshyModel_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".fbx";
        string fullAbs = Path.Combine(dirAbs, fileName);
        File.WriteAllBytes(fullAbs, fbxBytes);

        string assetPath = "Assets/MeshyModels/" + fileName;
        log?.Invoke("💾 Meshy: FBX 保存完了: " + assetPath);

        // ⑤ import
        AssetDatabase.ImportAsset(assetPath);
        AssetDatabase.Refresh();

        // ⑥ instantiate prefab
        var modelPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
        if (modelPrefab == null)
            throw new Exception("FBXからGameObjectを取得できませんでした: " + assetPath);

        var instance = (GameObject)PrefabUtility.InstantiatePrefab(modelPrefab);
        instance.name = Path.GetFileNameWithoutExtension(fileName);
        instance.transform.position = Vector3.zero;

        // ⑦ optional: setup animator (if any clips exist)
        var clips = AssetDatabase.LoadAllAssetsAtPath(assetPath)
            .OfType<AnimationClip>()
            .Where(c => !c.name.StartsWith("__preview__"))
            .ToList();

        if (clips.Count > 0)
        {
            var firstClip = clips[0];
            log?.Invoke("🎞 Meshy: 自動再生クリップ: " + firstClip.name);

            string controllerPath = $"Assets/MeshyModels/{instance.name}_Controller.controller";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);

            var sm = controller.layers[0].stateMachine;
            var state = sm.AddState("Play");
            state.motion = firstClip;
            sm.defaultState = state;

            var animator = instance.GetComponent<Animator>();
            if (animator == null) animator = instance.AddComponent<Animator>();
            animator.runtimeAnimatorController = controller;

            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            log?.Invoke("✅ Meshy: Animator設定完了");
        }
        else
        {
            log?.Invoke("ℹ Meshy: クリップが無いのでモデル配置のみ");
        }

        Selection.activeGameObject = instance;
        return instance;
    }

    private static async Task SendAsync(UnityWebRequest req)
    {
        var op = req.SendWebRequest();
        while (!op.isDone) await Task.Delay(50);
    }
}
