# LogKit

게임 로그 수집 → 로컬 버퍼링 → 5초 주기 서버 전송 유니티 패키지.

## 설치

Package Manager → `Add package from git URL`:

```
https://github.com/Bo-sung/logkit.git?path=package#v0.12.0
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
| `LOGKIT_RELEASE_BACKEND` | `local` \| `disabled` \| `posthog` \| `logkit` \| `gcp` | 릴리스 전용. `local`은 로컬 진단, `gcp`는 동의 후 세션 요약만 전송(0.10.0+) |
| `LOGKIT_DEVELOPMENT_UPLOAD` | `enabled` \| `disabled` \| `gcp` | 개발 전용. 사내 전송, 로컬 기록, 동의 후 GCP 세션 요약(0.11.0+) 중 선택 |
| `LOGKIT_GCP_INGEST_URL` | `https://<service>.run.app/v1/session-summary` | `gcp` 필수. Cloud Run 서비스의 HTTPS 주소와 고정 경로. 명시적 포트, 쿼리, 인증 정보, 리디렉션 금지 |
| `LOGKIT_GCP_BUILD_NO` | 1~999999999 | `gcp` 필수. 수집기에 등록한 정책별 빌드 번호. 앞자리 0과 부호 금지 |
| `LOGKIT_GCP_SAMPLE_BPS` | 0~10000 | 미설정과 0은 전송 중지. 100은 1%, 10000은 100%. 0보다 크면 서버의 해당 빌드 정책과 일치시킨다 |
| `LOGKIT_LOCAL_RETENTION_DAYS` | 양의 정수 (기본 `7`) | 선택. `local` 모드 로그 최대 보관 일수 |
| `LOGKIT_LOCAL_MAX_SIZE_MB` | 양의 정수 (기본 `100`) | 선택. `local` 모드 로그 최대 누적 용량(MB) |
| `LOGKIT_SERVER_URL` | `http://<로그 서버 IP>:5000/api/logs` | 사내 서버로 전송하는 개발 빌드와 릴리스 `logkit` 모드 필수. localhost 금지 |
| `LOGKIT_UPLOAD_KEY` | 프로젝트 업로드 키 | 사내 서버로 전송하는 개발 빌드와 릴리스 `logkit` 모드 필수. CI에서는 **비밀값**으로 저장 |
| `LOGKIT_POSTHOG_API_KEY` | `phc_...` | 릴리스 `posthog` 모드 필수(Personal Key `phx_` 금지) |

- 릴리스 `local` 모드는 `Application.persistentDataPath/Logs/Local/`에 `localOnly: true` 헤더와 함께 JSONL·`metrics.json`·`summary.json`을 저장하며, 실행 환경·구간 성능 집계와 민감정보 마스킹을 자동 수행한다. 추후 `logkit` 모드로 업데이트해도 로컬 전용 로그는 자동 업로드되지 않으며, 사용자 외부 텔레메트리 동의 상태(`SetTelemetryEnabled`)와 무관하게 로컬 진단 기록이 유지된다.
- 개발 플레이어에서 로컬 로그만 남기려면 빌드 시 `LOGKIT_DEVELOPMENT_UPLOAD=disabled`를 지정합니다(0.8.2+). 서버 주소·키를 넣지 않으며 Inspector나 `Configure` 값이 있어도 업로드하지 않습니다. 에디터 플레이 모드와 릴리스 설정에는 영향이 없습니다.
- GCP 주소나 빌드 번호가 누락되거나 잘못된 값이 있으면 `LOGKIT_OPTIONAL=1`에서도 빌드가 실패합니다.
- localhost 주소는 `LOGKIT_ALLOW_LOCALHOST=1`일 때만 허용합니다.
- 빌드 중에 `Assets/Resources/LogKitBuildConfig.json`이 만들어지고, 빌드가 끝나면 지워집니다.
- GCP 개발·릴리스 빌드에서는 빌드 설정이 고정됩니다. Inspector와 `Configure`로 다른 수집기를 켤 수 없습니다.

## GCP 세션 요약

Unity CI의 **프로젝트 관리 → + GCP 요약 변수**에서 공개 설정을 추가한 뒤 **새 빌드**에서 빌드 종류에 맞는 로그 메뉴를 고른다. 프로젝트별 기본값은 유지해도 된다.

| 종류 | 메뉴 | CI가 이 빌드에만 추가하는 심볼 |
| --- | --- | --- |
| 개발 | 개발 로그 (LogKit) → GCP 세션 요약 | `LOGKIT_GCP_DEVELOPMENT` |
| 릴리스 | 릴리스 로그 (LogKit) → GCP 세션 요약 | `LOGKIT_GCP_RELEASE` |

직접 빌드할 때도 위 심볼을 `BuildPlayerOptions.extraScriptingDefines`에 지정하면 설정 파일이 손상되거나 누락될 때 다른 수집기로 전환되지 않는다. 에디터 플레이 모드는 이 설정의 영향을 받지 않는다. Google 키, 서비스 계정 JSON, IAM 토큰, 사내 업로드 키, PostHog 토큰을 플레이어에 넣지 않는다. IAM 전용 수집기는 일반 플레이어에서 직접 호출하면 403을 반환한다. 시험 인증은 게임 외부의 승인된 중계에서 처리한다. 운영 전에는 게임 요청을 받는 수집 주소, 수집 동의와 비용 제한을 별도로 검증한다.

아래는 게임에서 각 시점에 호출하는 예다. `SetGcpConsent`는 Unity 메인 스레드에서 호출한다. 이전 LogKit·PostHog 선택과 `SetTelemetryEnabled(true)`는 GCP 동의로 처리되지 않는다. 동의를 저장한다면 게임이 계정과 고지 버전을 확인한 뒤 실행마다 전달한다.

```csharp
// 현재 사용자의 동의가 확인된 시점
bool sampled = GameLogger.SetGcpConsent(consented);

// 실제 플레이 구간마다 새로 발생한 수치만 더한다. 예시는 한 구간이다.
if (sampled)
    GameLogger.AddGcpActivity(activeSeconds: 20, runsEnded: 1, attempts: 10, hits: 7);

// 정상 종료를 준비할 때 한 번 호출한다.
bool started = GameLogger.SubmitGcpSummary();
```

- 철회·계정 변경 시 즉시 `GameLogger.SetGcpConsent(false)`를 호출하고 게임 측 누적값도 지운다. 진행 중 요청의 취소를 시도한다. 이미 접수된 자료는 별도로 처리한다.
- 정수 증가량을 입력한다. 활동 시간은 메뉴와 일시정지 시간을 제외한다. 명중은 같은 구간의 시도 수 이하여야 한다. 제출 전에 동의가 바뀌면 이전 누적량을 버린다. 실행당 표본은 한 번만 추출한다.
- 위 API의 v1 본문은 `schema_version`, 제출 시 생성한 `report_id`, `build_no`, `active_seconds`, `runs_ended`, `attempts`, `hits` 7개 필드다. 일반 로그, 예외, `Track`, `Count`, `Measure`, 과거 파일은 전송하지 않는다.
- 누적 활동 시간이 0이면 제출하지 않는다. `SubmitGcpSummary()`의 반환값은 전송 시작 여부다. `GetStatusSnapshot().lastUploadStatus`가 `Accepted`이면 HTTP 202를 받은 상태다. 수집기의 저장 결과는 별도로 확인한다.
- 네트워크를 기다리며 종료를 막지 않는다. 종료 직전 자동 제출은 유실될 수 있어 종료 준비 단계에서 미리 제출한다. 실패·거절·강제 종료 시 디스크 저장, 다음 실행 재전송, 다른 서비스로의 우회는 없다.

### 확장 통계 v2

0.12.0부터 지원한다. 수집기가 먼저 `POST /v2/session-summary`와 해당 게임의 스킬 코드 목록을 지원해야 한다. CI의 입력 주소는 계속 `/v1/session-summary`로 끝난다. 별도 고지와 동의를 받은 게임에서만 아래 API를 사용한다. 기존 요약 동의를 확대 해석하지 않는다.

```csharp
// 사용자와 고지 버전을 확인한 뒤 메인 스레드에서 한 번 호출한다.
GcpSessionDetails details = GameLogger.SetGcpDetailedConsent(acceptedDetails);
if (details != null)
{
    // 실제 게임에서는 각 이벤트가 일어날 때 기록한다.
    details.Growth(0, 1, 1, 1, 200, initial: true);
    details.Wallet(0, 0, 200, 200);
    GameLogger.AddGcpActivity(10, attempts: 3, hits: 2);
    details.RoutePoint(10, 1, 1, 25, -7);
    details.Purchase(10000, 12000, 1, 1, "skill_a", 1, 150, 50, automatic: false);
    details.RunEnded(10000, 1, 1, 25, -7, 1, 200, 4000, GcpRunEndReason.AbandonedToTitle);
    GameLogger.AddGcpActivity(0, runsEnded: 1);
    details.MarkMenuExit();
    GameLogger.SubmitGcpSummary();
}
```

- 거절·표본 제외 시 기록기는 `null`이다. 철회·계정 전환 시 `GameLogger.SetGcpConsent(false)`로 이전 기록기를 닫고 구독과 게임 측 시계도 초기화한다. 동의 범위를 바꾸면 이전 수치가 지워진다.
- 경로는 실제 조작 누적 시간의 10초 경계마다 게임 내 X/Z를 정수 미터로 기록한다. 런 번호와 맵 코드는 숫자로 지정한다. 메뉴에는 0을 사용할 수 있다.
- 구매는 성공 시점의 UTC 기기 시각과 게임이 넘긴 활동 시간·동의 후 경과 시간(각각 밀리초), 코드·등급·실제 비용·잔액·자동 구매 여부를 담는다. 코드는 수집기에서 허용한 값만 사용한다. 메뉴에서 구매하면 활동 시간이 0초여도 제출할 수 있다.
- 재화 변동은 양수로 입력한다. 획득 출처는 건물 0, 보행자 1, 차량 2, 기타 3, 적 4다. 스킬 지출 5는 `Purchase`가 이미 반영한다. 나머지 지출은 6이다. 활동 시간 기준 1분 합계와 마지막 잔액을 소수 둘째 자리까지 보낸다.
- 성장과 종료 시각은 활동 밀리초, 키는 데시미터, 진행도는 0~10000(미상은 -1)이다. 빌드 종류와 메뉴 종료 여부를 포함하며 제출은 실행당 최대 한 번이다.
- 한 본문은 256 KiB 이내다. 경로 2160점, 구매 512건, 재화 360분, 성장 256건, 종료 128건까지 보관한다. 상한이나 잘못된 입력으로 빠진 항목은 각각 `truncated`의 비트 1·2·4·8·16으로 구분한다.
