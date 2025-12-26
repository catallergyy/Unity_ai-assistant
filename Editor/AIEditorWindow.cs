// Assets/Editor/AIEditorWindow.cs
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;


public class AIEditorWindow : EditorWindow
{
    private string apiKey = "";
    private string prompt = "このオブジェクトを上下にゆっくり動かすスクリプトを作ってください。";
    private string log = "";
    private bool autoAttach = true;
    private const string generatedFolder = "Assets/GeneratedScripts/";
    private string meshyApiKey = "";
    private string meshyPrompt = "a cute low-poly fox";
    private bool attachAfterMeshy = true;


    // 禁止トークン（簡易）
    private static readonly string[] bannedTokens = new[] {
        "System.IO", "System.Net", "System.Diagnostics", "Process", "File.", "Directory.", "DllImport", "PInvoke", "unsafe", "Reflection", "Assembly.Load", "HttpClient"
    };

    [MenuItem("Window/AI Assistant")]
    public static void ShowWindow()
    {
        GetWindow<AIEditorWindow>("AI Assistant");
    }

    /// <summary>
    /// AI が返してきたコードを Unity 用にクリーニングする
    /// </summary>
    private string CleanAICode(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;

        string code = raw;

        // 1) 先頭と末尾の空白削除
        code = code.Trim();

        // 2) コードブロックマーカー削除（``` や ```csharp）
        code = code.Replace("```csharp", "");
        code = code.Replace("```cs", "");
        code = code.Replace("```C#", "");
        code = code.Replace("```", "");

        // 3) 先頭に説明文が混ざる場合 → 最初の "using UnityEngine" 以降を抽出
        int unityUsingIndex = code.IndexOf("using UnityEngine");
        if (unityUsingIndex > 0)
        {
            code = code.Substring(unityUsingIndex);
        }

        // 4) 「public class {name} : MonoBehaviour」が出るまで余計な文を削除
        var classMatch = System.Text.RegularExpressions.Regex.Match(
            code,
            @"public\s+class\s+\w+\s*:\s*MonoBehaviour"
        );
        if (classMatch.Success)
        {
            int classIndex = classMatch.Index;
            code = code.Substring(classIndex - "using UnityEngine;\n\n".Length);
        }

        // 5) 余計な空行をまとめる
        code = System.Text.RegularExpressions.Regex.Replace(code, @"\n{3,}", "\n\n");

        // 6) 行頭の BOM や制御文字を削除
        code = code.Replace("\uFEFF", "");

        // 最終整形して返す
        return code.Trim();
    }
    // クラス名から型を探す（アセンブリ全部を総当たり）
    private Type FindTypeByClassName(string className)
    {
        // 完全修飾名 (Namespace.ClassName) でまず探す
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType(className);
            if (t != null) return t;
        }

        // クラス名だけ一致で探す（Namespace なし）
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetTypes().FirstOrDefault(type => type.Name == className);
            if (t != null) return t;
        }

        return null;
    }

    private void OnEnable()
    {
        apiKey = EditorPrefs.GetString("AIEditor_APIKey", "");
        meshyApiKey = EditorPrefs.GetString("Meshy_APIKey", "");
    }

    private void OnDisable()
    {
        EditorPrefs.SetString("AIEditor_APIKey", apiKey);
        EditorPrefs.SetString("Meshy_APIKey", meshyApiKey);
    }

    private void OnGUI()
    {
        GUILayout.Label("AI Script Generator", EditorStyles.boldLabel);
        EditorGUILayout.Space();

        EditorGUILayout.LabelField("1) API Key (stored locally in EditorPrefs):");
        apiKey = EditorGUILayout.PasswordField(apiKey);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("2) 指示 (プロンプト):");
        prompt = EditorGUILayout.TextArea(prompt, GUILayout.Height(80));

        autoAttach = EditorGUILayout.ToggleLeft("生成後に選択中のオブジェクトへ自動アタッチ", autoAttach);

        EditorGUILayout.Space();
        if (GUILayout.Button("Generate Script and Attach", GUILayout.Height(30)))
        {
            _ = GenerateAndAttachFlow();
        }
        EditorGUILayout.Space(10);
        GUILayout.Label("Meshy 3D Generator", EditorStyles.boldLabel);

        EditorGUILayout.LabelField("Meshy API Key (stored locally in EditorPrefs):");
        meshyApiKey = EditorGUILayout.PasswordField(meshyApiKey);

        EditorGUILayout.LabelField("Meshy Prompt:");
        meshyPrompt = EditorGUILayout.TextArea(meshyPrompt, GUILayout.Height(50));

        attachAfterMeshy = EditorGUILayout.ToggleLeft("3D生成後にAIスクリプトを生成してアタッチする", attachAfterMeshy);

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Generate 3D (Meshy)", GUILayout.Height(28)))
        {
            _ = GenerateMeshyOnly();
        }
        if (GUILayout.Button("Generate 3D + Attach Script", GUILayout.Height(28)))
        {
            _ = GenerateMeshyAndAttachScript();
        }
        EditorGUILayout.EndHorizontal();



        EditorGUILayout.Space();
        GUILayout.Label("Log:");
        EditorGUILayout.TextArea(log, GUILayout.Height(200));

    }

    private async Task GenerateAndAttachFlow()
    {
        var selected = Selection.activeGameObject;
        if (selected == null)
        {
            log = "❗ Hierarchy で対象の GameObject を選択してください。";
            Repaint();
            return;
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            log = "❗ APIキーが未設定です。上に入力してください。";
            Repaint();
            return;
        }

        log = "⏳ AI に問い合わせ中...";
        Repaint();

        // 安全なシステムプロンプト（テンプレート）
        string systemPrompt = @"
あなたは Unity 用の C# MonoBehaviour クラスを生成するアシスタントです。
**出力ルール（厳格）**
1) 出力は**コードのみ**にしてください（説明文は不可）。
2) 必ず `using UnityEngine;` を含め、public class CLASSNAME : MonoBehaviour { ... } の形式で1クラスだけ出力してください。
3) 余計な using、ファイル操作、ネットワーク、Reflection、DLLインポートなどは禁止です。
4) 変数は public にして Inspector で調整可能にしてください。
5) 危険API（System.IO, System.Net, Process 等）は使わないでください。
";

        string userPrompt = prompt + "\n\n（注意：上記ルールに従ってください）";

        try
        {
            string aiCode = await QueryOpenAI(apiKey, systemPrompt, userPrompt);

            // お掃除処理を実行（重要）
            aiCode = CleanAICode(aiCode);

            // 取得した文字列の整形
            aiCode = aiCode.Trim();

            // 禁止トークンチェック
            foreach (var t in bannedTokens)
            {
                if (aiCode.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    log = $"❌ 生成結果に禁止トークン '{t}' が含まれているため処理を中止しました。\n生成結果:\n{aiCode}";
                    Repaint();
                    return;
                }
            }

            // 最低限の形チェック
            if (!aiCode.Contains("using UnityEngine") || !Regex.IsMatch(aiCode, @"public\s+class\s+\w+\s*:\s*MonoBehaviour"))
            {
                log = "❌ 生成結果が期待する MonoBehaviour クラス形式ではありませんでした。\n生成結果:\n" + aiCode;
                Repaint();
                return;
            }

            // クラス名抽出
            string className = ExtractClassName(aiCode);
            if (string.IsNullOrEmpty(className))
            {
                log = "❌ クラス名を抽出できませんでした。生成結果を確認してください。\n" + aiCode;
                Repaint();
                return;
            }

            // 保存
            if (!Directory.Exists(generatedFolder))
                Directory.CreateDirectory(generatedFolder);

            string filePath = Path.Combine(generatedFolder, className + ".cs");
            File.WriteAllText(filePath, aiCode, Encoding.UTF8);

            AssetDatabase.Refresh(); // コンパイルトリガー
            log = $"✅ スクリプトを生成しました: {filePath}\nUnityのコンパイルを待っています...";
            Repaint();

            // コンパイル開始をトリガー
            AssetDatabase.Refresh();
            log = $"✅ スクリプトを生成しました: {filePath}\nUnityのコンパイルを待っています...";
            Repaint();

            // ---- ここから新しい処理 ----

            // 最大5秒間（20回 × 0.25秒）コンパイル完了を待ちながら型を探す
            Type scriptType = null;
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(250); // 0.25秒待つ
                scriptType = FindTypeByClassName(className);
                if (scriptType != null)
                    break;
            }

            if (scriptType == null)
            {
                log += $"\n❌ クラス '{className}' の型が一定時間待ってもアセンブリ内で見つかりませんでした。";
                log += "\n   ・Console にコンパイルエラーが出ていないか確認してください。";
                log += "\n   ・クラス名とファイル名が一致しているか確認してください。";
                Repaint();
                return;
            }

            log += $"\n✅ スクリプトの型を取得しました: {scriptType.FullName}";

            // 生成時に保持していた selected を使ってアタッチ
            if (autoAttach)
            {
                if (selected != null)
                {
                    selected.AddComponent(scriptType);
                    log += $"\n✅ {selected.name} に {className} をアタッチしました。";
                }
                else
                {
                    log += "\n⚠ 生成時に選択していたオブジェクトが失われています（選択が外れた可能性があります）。";
                }
            }
            else
            {
                log += "\nℹ 自動アタッチはオフになっています。";
            }

            Repaint();


        }
        catch (Exception ex)
        {
            log = "❌ エラー: " + ex.Message + "\n" + ex.StackTrace;
            Repaint();
        }
    }

    // クラス名を抽出（public class NAME : MonoBehaviour）
    private string ExtractClassName(string code)
    {
        var m = Regex.Match(code, @"public\s+class\s+([A-Za-z_]\w*)\s*:\s*MonoBehaviour");
        if (m.Success) return m.Groups[1].Value;
        return null;
    }

    // ChatGPT API 呼び出し（Chat Completions v1 のサンプル）
    private async Task<string> QueryOpenAI(string key, string systemPrompt, string userPrompt)
    {
        var url = "https://api.openai.com/v1/chat/completions";

        // JSON を手書きで作る（Unity の JsonUtility を使わない）
        string json = $@"
{{
  ""model"": ""gpt-4o-mini"",
  ""messages"": [
    {{ ""role"": ""system"", ""content"": {EscapeJson(systemPrompt)} }},
    {{ ""role"": ""user"", ""content"": {EscapeJson(userPrompt)} }}
  ],
  ""temperature"": 0.0
}}";

        using (UnityWebRequest req = new UnityWebRequest(url, "POST"))
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            req.uploadHandler = new UploadHandlerRaw(body);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.SetRequestHeader("Authorization", "Bearer " + key);

            var op = req.SendWebRequest();
            while (!op.isDone) await Task.Delay(50);

#if UNITY_2022_1_OR_NEWER
            if (req.result != UnityWebRequest.Result.Success)
#else
        if (req.isNetworkError || req.isHttpError)
#endif
            {
                throw new Exception($"API error: {req.error}\n{req.downloadHandler.text}");
            }

            string responseText = req.downloadHandler.text;

            // "content": " .... " を雑に抜き出す
            var match = Regex.Match(responseText, @"""content"":\s*""(?<c>(\\.|[^""])*)""");
            if (match.Success)
            {
                string content = Regex.Unescape(match.Groups["c"].Value);
                return content;
            }

            return responseText;
        }
    }

    // 補助関数：JSON の中に入れるためのエスケープ
    private string EscapeJson(string s)
    {
        if (s == null) return "null";
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "") + "\"";
    }
    private void AppendLog(string s)
    {
        log += (string.IsNullOrEmpty(log) ? "" : "\n") + s;
        Repaint();
    }

    private async Task GenerateMeshyOnly()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(meshyApiKey))
            {
                log = "❗ Meshy APIキーが未設定です。";
                Repaint();
                return;
            }

            log = "⏳ Meshy: 3D生成を開始...";
            Repaint();

            var go = await MeshyGenerator.GenerateAndInstantiateFbxAsync(meshyApiKey, meshyPrompt, AppendLog);
            AppendLog($"✅ Meshy: 生成モデルを配置しました: {go.name}");
        }
        catch (Exception ex)
        {
            log = "❌ Meshy エラー: " + ex.Message + "\n" + ex.StackTrace;
            Repaint();
        }
    }

    private async Task GenerateMeshyAndAttachScript()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(meshyApiKey))
            {
                log = "❗ Meshy APIキーが未設定です。";
                Repaint();
                return;
            }
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                log = "❗ OpenAI APIキーが未設定です。";
                Repaint();
                return;
            }

            log = "⏳ Meshy: 3D生成を開始...";
            Repaint();

            var go = await MeshyGenerator.GenerateAndInstantiateFbxAsync(meshyApiKey, meshyPrompt, AppendLog);

            if (!attachAfterMeshy)
            {
                AppendLog("ℹ 3D生成後のアタッチはOFFです。");
                return;
            }

            // ここが“合体”の核心：
            // 生成したモデルを選択状態にして、既存のフローをそのまま使う（最小変更）
            Selection.activeGameObject = go;

            AppendLog("⏳ AI: 生成したモデルにスクリプトを生成＆アタッチします...");
            await GenerateAndAttachFlow(); // 既存の処理を再利用
        }
        catch (Exception ex)
        {
            log = "❌ Meshy+Attach エラー: " + ex.Message + "\n" + ex.StackTrace;
            Repaint();
        }
    }


}
