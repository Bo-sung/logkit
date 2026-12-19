# LogKit

게임 로그 수집 → 로컬 버퍼링 → 5초 주기 서버 전송 유니티 패키지.

## 설치

Package Manager → `Add package from git URL`:

```
https://github.com/Bo-sung/logkit.git?path=package#v0.9.0
```

## 사용법

설치만 하면 자동으로 부트스트랩된다. 첫 씬에 `GameLogger` 컴포넌트를 배치하면
Inspector 설정을 그대로 쓰고, 없으면 코드 기본값으로 생성된다. 로그는 바로 호출한다:

```csharp
using LogKit;

GameLogger.Info("Combat", "보스 격파");
GameLogger.Warn("System", "낮은 프레임 감지");
GameLogger.Data("Error", "Run", "런 실패", new MetricSample { key = "RunDuration" });

// 인스펙터 대신 코드로 설정을 넣을 때 — 기동 초반에 호출한다 (null 항목은 기존 값 유지)
GameLogger.Configure(
    developmentServerUrl: "http://localhost:5000/api/logs",
    releaseServerUrl: "http://localhost:5000/api/logs");

// 지표 — 서버 대시보드에서 세션·월 단위로 집계된다
GameLogger.Count("EnemyDefeated");   // 발생 횟수 +1
GameLogger.Measure("RunDuration", 5); // 값 기록(횟수 + 합계 → 평균 자동 계산)
```

- `Debug.Log` 계열은 설정을 끄지 않는 한 자동 수집된다.
- 메인 메뉴 전환처럼 세션 중간에 확실히 보내야 할 때는 `GameLogger.FlushNow()`를 부른다. 큐를 파일에 쓰고 서버로 보내며, 기본 3초까지만 기다린다. 전환 직전이나 로딩 화면에서 부른다.
- 앱이 일시정지(`OnApplicationPause`)되면 `Flush On Pause`가 켜진 동안 1초까지 기다려 보낸다.
- 강제 종료는 막을 수 없다. 그때 보내지 못한 로그는 로컬 파일에 남아 다음 기동에 재전송된다.
- 파일 기록은 전용 워커 스레드가 담당하므로 고빈도 수집에도 프레임을 막지 않는다.
- 세션당 기록 상한은 없다. 플레이 중 5초마다(`Upload Interval Seconds`) 새로 쌓인 로그만 이어서 보내고, 종료 때 남은 것을 마무리 전송한다.
- 한 파트는 최대 20,000건 또는 4MB(압축 전)다. 실패하면 보낸 위치를 기억해 두었다가 다음 주기·다음 기동에 이어서 보낸다(서버 병합은 멱등).
- 서버 주소·API 키 등은 씬에 배치한 `GameLogger` 컴포넌트의 Inspector에서 바꾼다(없으면 코드 기본값).
- 데이터는 `Application.persistentDataPath/Logs/{세션ID}.jsonl`과 `{세션ID}.metrics.json`에 버퍼링되고, 보낸 위치는 `{세션ID}.progress.json`에 남는다. 마무리 전송이 끝나면 모두 지워진다.

자세한 운영 방식과 수신 서버는 저장소 루트 README를 참고한다.

## 맵 윗면 캡처 (에디터)

`Tools > LogKit > 맵 윗면 캡처` 창은 씬을 위에서 수직으로 내려다본 이미지(`<씬>.png`)와 그 이미지가 덮는 월드 좌표 범위
(`<씬>.json`: minX·maxX·minZ·maxZ)를 만든다. 대시보드는 이 범위로 이미지를 위치 히트맵·리플레이 배경에 맞춰 깐다.

- **열린 씬 찍기** 또는 프로젝트 창에서 씬 에셋을 여러 개 고른 뒤 **고른 씬 찍기**.
- **절단 높이(Y)**: 이 높이에서 아래를 찍으므로 그보다 높은 지붕·천장은 잘린다. 실내 맵은 바닥 + 2~3m 정도가 알맞다.
- **범위**: 기본은 렌더러 경계(너무 큰 하늘·바닥 판은 `렌더러 최대 크기`로 제외) + 여백을 정사각형으로 맞춘 값. 맵에 맞지 않으면 **범위 직접 지정**.
- **밝게 찍기**: 밤 조명 대신 평면 주변광과 위에서 비추는 임시 조명으로 찍고 안개를 끈 뒤 원래대로 되돌린다.
- 결과는 프로젝트 루트의 `LogKitMaps/`(설정 가능)에 저장된다. 대시보드 리플레이 페이지의 **맵 배경 이미지 관리**에 PNG와 JSON을 올리거나,
  **서버에 바로 올리기**를 켜고 호환되는 분석 서버 주소(`http://` 또는 `https://` 절대 주소)와 API 키를 직접 넣으면 찍자마자 `POST /api/maps/{씬}`으로 등록한다.
  API 키는 메모리에만 두며 에디터에 저장하지 않으므로 창을 닫으면 다시 입력해야 한다.

## 에디터 로컬 설정 및 진단 창

`Tools > LogKit > 설정 및 상태` 창에서 서버 주소·키 입력부터 전송 상태 확인까지 에디터에서 끝낼 수 있다.

- **인계 파일 불러오기/붙여넣기**: 운영자가 준 `<프로젝트>.txt` 인계 파일을 불러오거나 내용을 붙여넣으면 URL과 `UPLOAD_KEY`가 자동으로 채워진다.
- **저장 위치**: 입력한 설정은 `UserSettings/LogKitLocal.json`에 저장되고 이 파일은 Git에서 자동 제외된다. 씬이나 프리팹에 키를 커밋할 필요가 없다.
- **에디터 Play 시 서버 업로드 허용**: 토글을 켜야 에디터 Play 로그가 서버로 올라간다. `/health` 연결 테스트로 서버 도달 여부를 먼저 확인할 수 있다.
- **진단 정보**: 실시간 세션·전송 상태, 즉시 전송(`FlushNow`), 로그 폴더 열기, GM 툴 바로 열기를 지원한다.
- **환경변수**: 에디터 Play에서도 `LOGKIT_SERVER_URL`과 `LOGKIT_UPLOAD_KEY`를 읽는다. 우선순위는 Inspector/`Configure` > `UserSettings/LogKitLocal.json` > 에디터 환경변수 > `LogKitBuildConfig` 순이다.

## 편의 API

```csharp
// 구간 소요 시간 자동 측정 — using 블록을 벗어날 때 걸린 시간(ms)을 기록한다
using (GameLogger.MeasureScope("StageLoad"))
{
    // ... 스테이지 로딩
}

// 카테고리 고정 경량 로거
var log = GameLogger.For("Combat");
log.Info("보스 격파");

// 데이터 오버로드 — 구조화된 payload를 함께 보낸다
GameLogger.Info("Run", "런 종료", payloadObj);
GameLogger.Warn("System", "메모리 부족", payloadObj);
GameLogger.Error("Combat", "예외 발생", payloadObj);

// 릴리스 로컬 전용(Local) 모드 보관·진단 설정 및 사용자 제보용 내보내기 (외부 전송 없음)
GameLogger.ConfigureLocal(retentionDays: 7, maxSizeMegabytes: 100);
string zipPath = GameLogger.ExportLocalLogs(); // Application.persistentDataPath/Logs/Exports/*.zip
GameLogger.OpenLocalLogFolder();
```

## Unity 6 개발 환경 지원

- Enter Play Mode Options(Domain Reload OFF)에서도 동작한다. 정적 상태를 재초기화하고 이전 세션의 잔여 큐를 이어서 보낸다.
- 첫 씬의 `Awake`/`OnEnable`에서 남긴 로그도 유실되지 않는다.
- 에디터와 빌드, MPPM 등 여러 프로세스가 같은 로그 폴더를 쓸 때 세션 잠금(`.lock`)으로 서로 덮어쓰지 않는다.

## 빌드 계약 (CI)

빌드할 때 패키지가 아래 환경변수를 읽어 빌드에 넣습니다. 프로젝트마다 빌드 스크립트를 만들 필요가 없습니다.

| 환경변수 | 값 | 비고 |
| --- | --- | --- |
| `LOGKIT_RELEASE_BACKEND` | `local` \| `disabled` \| `posthog` \| `logkit` | 릴리스 빌드 전용. `local` 단독 설정 시 서버 주소·키 없이 외부 통신 0건 로컬 전용 진단 빌드를 생성(0.9.0+) |
| `LOGKIT_LOCAL_RETENTION_DAYS` | 양의 정수 (기본 `7`) | 선택. `local` 모드 로그 최대 보관 일수 |
| `LOGKIT_LOCAL_MAX_SIZE_MB` | 양의 정수 (기본 `100`) | 선택. `local` 모드 로그 최대 누적 용량(MB) |
| `LOGKIT_SERVER_URL` | `http://<로그 서버 IP>:5000/api/logs` | 개발 빌드·릴리스 `logkit` 모드 필수. localhost 금지 |
| `LOGKIT_UPLOAD_KEY` | 프로젝트 업로드 키 | 개발 빌드·릴리스 `logkit` 모드 필수. CI에서는 **비밀값**으로 저장 |
| `LOGKIT_POSTHOG_API_KEY` | `phc_...` | 릴리스 `posthog` 모드 필수(Personal Key `phx_` 금지) |

- 릴리스 `local` 모드는 `Application.persistentDataPath/Logs/Local/`에 `localOnly: true` 헤더와 함께 JSONL·`metrics.json`·`summary.json`을 저장하며, 실행 환경·구간 성능 집계와 민감정보 마스킹을 자동 수행한다. 추후 `logkit` 모드로 업데이트해도 로컬 전용 로그는 자동 업로드되지 않으며, 사용자 외부 텔레메트리 동의 상태(`SetTelemetryEnabled`)와 무관하게 로컬 진단 기록이 유지된다.
- 개발 플레이어에서 로컬 로그만 남기려면 빌드 시 `LOGKIT_DEVELOPMENT_UPLOAD=disabled`를 지정합니다(0.8.2+). 서버 주소·키를 넣지 않으며 Inspector나 `Configure` 값이 있어도 업로드하지 않습니다. 에디터 플레이 모드와 릴리스 설정에는 영향이 없습니다.
- 두 값이 없으면 빌드가 실패합니다. 로컬에서 빌드할 때만 `LOGKIT_OPTIONAL=1`로 건너뛸 수 있습니다.
- localhost 주소는 `LOGKIT_ALLOW_LOCALHOST=1`일 때만 허용합니다.
- 빌드 중에 `Assets/Resources/LogKitBuildConfig.json`이 만들어지고, 빌드가 끝나면 지워집니다.
- 게임 실행 때 Inspector나 `Configure`에 값이 있으면 그 값을 쓰고, 없을 때만 빌드 설정을 씁니다.
