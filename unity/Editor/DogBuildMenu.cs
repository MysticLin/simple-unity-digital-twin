// DogBuildMenu.cs —— 一键打包 Windows 版（免去每次翻 Build Settings）
//
// 用法：菜单栏 Tools ▸ 菜鱼狗 ▸ 打包 Windows 版
// 产物：项目根目录 Build/CaiYuDog.exe（含同目录 Data 文件夹，需一起分发）

#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

public static class DogBuildMenu
{
    // 如果主场景不是这个，改这里即可
    const string MainScene = "Assets/Dog.unity";

    [MenuItem("Tools/菜鱼狗/打包 Windows 版")]
    public static void BuildWindows()
    {
        if (!System.IO.File.Exists(MainScene))
        {
            EditorUtility.DisplayDialog("打包", "找不到主场景：" + MainScene + "\n请在 DogBuildMenu.cs 里改成实际场景路径。", "知道了");
            return;
        }

        // 输出名跟随 Project Settings 里的 Product Name，改名不用动代码
        string outputPath = "Build/" + Application.productName + ".exe";

        BuildPlayerOptions opts = new BuildPlayerOptions
        {
            scenes = new[] { MainScene },
            locationPathName = outputPath,
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.None,
        };

        BuildReport report = BuildPipeline.BuildPlayer(opts);
        if (report.summary.result == BuildResult.Succeeded)
        {
            Debug.Log("[菜鱼狗] 打包完成：" + outputPath);
            EditorUtility.RevealInFinder(outputPath);
        }
        else
        {
            Debug.LogError("[菜鱼狗] 打包失败：" + report.summary.result);
        }
    }
}
#endif
