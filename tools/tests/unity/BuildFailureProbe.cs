// LogKit 빌드 실패 경로 프로브.
//
// server/tests/UnityContractTests.cs 가 임시 Unity 프로젝트의 Assets/Editor/ 아래로 복사해 두는
// 계약 전용 스크립트다. 평소(LOGKIT_FAIL_BUILD_PROBE 미설정)에는 완전히 무해하게 아무 동작도 하지 않는다.
// LOGKIT_FAIL_BUILD_PROBE=1 로 플레이어 빌드를 실행하면 LogKitBuildStep(callbackOrder = 0) 이후에 실행되어
// BuildFailedException 을 던짐으로 OnPostprocessBuild 가 생략되는 실제 빌드 실패 경로를 재현한다.
// 그 결과 Assets/Resources/LogKitBuildConfig.json 이 프로젝트에 남게 되고,
// 다음 빌드의 OnPreprocessBuild 진입 즉시 회수되는지 LogKitContractDriver 가 확인한다.
//
// LogKit.Editor 어셈블리는 autoReferenced = false 이고 LogKitBuildStep 은 internal 이라
// 이 파일에서 형식을 직접 참조하지 않는다. 회수 대상 파일 이름만 상수로 옮겨 적는다.

using System;
using System.IO;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// LogKitBuildStep 이 만든 빌드 설정 파일이 제자리에 있는지 확인하고,
/// LOGKIT_FAIL_BUILD_PROBE=1 일 때만 의도적으로 빌드를 실패시키는 전처리 훅.
/// </summary>
public sealed class BuildFailureProbe : IPreprocessBuildWithReport
{
    /// <summary>"1"으로 설정한 플레이어 빌드에서만 실패 경로를 재현한다.</summary>
    public const string FailVariable = "LOGKIT_FAIL_BUILD_PROBE";

    // LogKitBuildStep 의 AssetPath 와 같은 값. internal 형식을 참조할 수 없어 이름은 옮겨 적되
    // 파일이 없으면 조용히 넘어가지 않고 실패로 밝혀 계약이 깨진 것을 드러낸다.
    private const string ConfigAssetPath = "Assets/Resources/LogKitBuildConfig.json";

    /// <summary>LogKitBuildStep(callbackOrder = 0) 의 전처리가 끝난 뒤 실행되는 순서.</summary>
    public int callbackOrder
    {
        get { return 1000; }
    }

    /// <summary>
    /// 환경변수가 켜진 빌드에서만 실패한다. 설정 파일이 보인다면(=정상 전처리 완료) 그대로 실패를 던지고,
    /// 보이지 않는다면 회수 계약이 앞당겨진 것이므로 그 자체로 실패를 던진다.
    /// 입력은 BuildReport 이며 본문에서는 아무 값도 읽지 않는다.
    /// </summary>
    public void OnPreprocessBuild(BuildReport report)
    {
        if (Environment.GetEnvironmentVariable(FailVariable) != "1")
        {
            return;
        }

        string filePath = Path.Combine(Application.dataPath, "Resources", "LogKitBuildConfig.json");
        if (!File.Exists(filePath))
        {
            throw new BuildFailedException(
                "[LogKitProbe] " + FailVariable + "=1 인데 " + ConfigAssetPath + " 가 없다. "
                + "빌드 전처리가 설정 파일을 만들기 전에 실패했거나 설정 파일이 너무 일찍 회수되었다.");
        }

        // OnPostprocessBuild 는 이 시점에 실행되지 않는다. 직렬화된 설정 파일이 프로젝트에 남는지 확인하는 지점이다.
        throw new BuildFailedException("intentional-probe-failure");
    }
}
