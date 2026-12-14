# LogServer — 공통 로그 수신 서버

LogKit 유니티 패키지가 보낸 게임 로그를 받아 저장·집계하고, 브라우저(GM툴)에서 열람하는 수신 서버. 게임 규칙을 담지 않는다.

```
gzip POST 수신 → 크기·키만 검사해 data/inbox에 저장 → 즉시 202
수신함 처리기(백그라운드 1개) → 도착순으로 검증(gzip·JSON·sessionId·partIndex) → 파트별 저장 + 원문(raw) 보존
→ 이번 바퀴에 건드린 세션마다 통합 CSV 재구성·월별 요약 재계산 한 번

Count/Measure 지표 → sessions/{id}.metrics.csv 저장 → 세션·월 단위 집계 + 파생 지표(명중률) 계산

브라우저 → /dashboard (GM툴) → 월별 세션 목록 · 항목 검색 · 지표 집계 · CSV/raw 내려받기 · 삭제
분석 서버 → /api/export/* 로 세션 복사 → 게임별 분석(버전·가설·총기·리플레이)
```

구성: `server/` (이 서버, 실행 프로젝트) · `core/` (세션 저장 형식·파서·인증을 담은 공용 라이브러리, [Bo-sung/logkit-core](https://github.com/Bo-sung/logkit-core) Git 서브모듈). 게임별 분석 서버는 별도 저장소([logkit-analytics-template](https://github.com/Bo-sung/logkit-analytics-template) 기반)다. 처음 복제할 때는 `git clone --recurse-submodules`를 쓴다.

## 실행

요구사항: .NET 8 SDK(빌드) 또는 ASP.NET Core 8 Runtime(실행만).

```bash
cd server
dotnet run        # http://0.0.0.0:5000 에서 대기
```

설정은 `appsettings.json`:

| 키 | 기본값 | 설명 |
| --- | --- | --- |
| Urls | `http://0.0.0.0:5000` | 대기 주소 |
| ApiKey | (비움) | 관리 키. 삭제·복원 등 데이터를 바꾸는 호출에 쓴다. 읽기·업로드 키를 비우면 조회·업로드에도 쓰인다(예전 단일 키 설정과 같은 동작). 비어 있으면 `/api/*`를 전부 401로 거부한다. `Projects`·`ProjectReadKeys`의 어떤 키든 전역 키(`ApiKey`·`ReadApiKey`·`UploadApiKey`)나 다른 프로젝트 키와 겹치면 기동하지 않는다(`ArgumentException`). 기존에 키를 공유하던 배포본은 업그레이드 전에 키를 교체해야 한다 |
| ReadApiKey | (비움) | 열람 키. GM 툴과 분석 서버(내보내기)가 쓴다. 조회만 허용하고 변경 호출은 403. 비우면 ApiKey |
| UploadApiKey | (비움) | 공용 업로드 키. `POST /api/logs`만 허용하며 프로젝트 라벨은 붙지 않는다. 비우면 ApiKey |
| Projects | `{}` | 프로젝트 이름 → 업로드 키. 예: `{"sample_game": "<키>", "project_b": "<키>"}`. 이 키로 올라온 로그는 그 프로젝트 라벨을 받는다(이름은 소문자·숫자·_·- 32자 이내). 클라이언트가 보낸 프로젝트 값은 무시한다 |
| ProjectReadKeys | `{}` | 프로젝트 이름 → 프로젝트 열람 키. GM 툴에 이 키를 넣으면 그 프로젝트 세션만 보이고 삭제·복원은 403이다. 다른 어떤 키와도 같으면 기동하지 않는다. `tools/project-keys.ps1`로 발급한다 |
| DataPath | `data` | CSV·raw 저장 루트(프로세스 작업 디렉터리 기준, 상시 운영 시 절대 경로 권장) |
| MaxBodyBytes | 5242880 | gzip 본문 상한(초과 시 413) |
| MaxDecompressedBytes | 67108864 | 압축 해제 상한(64 MiB). 넘는 본문은 202 응답 뒤 비동기로 `data/inbox/failed/`에 격리된다 |
| MaxInboxBytes | 536870912 | 수신함 총 대기 용량 상한(512 MiB, 0 이하 무제한). 초과 시 503 반환 |
| UploadRateLimitPerMinute | 600 | `POST /api/logs` 분당 요청 제한(0 이하 무제한). 초과 시 429 반환 |
| KeepRawJsonl | true | 수신 원문을 `data/raw/`에 보존할지 여부 |
| RawRetentionDays | 90 | raw 보존 일수. 기동 시 경과분을 삭제 |
| TrashRetentionDays | 7 | 휴지통 보관 일수. 기동 직후와 매시간 확인해 삭제한 지 이만큼 지난 세션을 영구 삭제(0 이하면 자동 삭제 안 함) |
| InboxProcessIntervalSeconds | 2 | 업로드가 오면 이만큼 더 기다렸다가 그사이 도착분까지 한 번에 처리 |
| DerivedMetrics | `[]` (비움) | 파생 지표 규칙. 분자·분모 지표 키의 몫을 계산한다. 키는 클라이언트 `GameLogger.Count`의 key와 일치 |

```json
"DerivedMetrics": [
  { "Name": "성공률", "Numerator": "SuccessCount", "Denominator": "TotalCount", "Unit": "%" }
]
```

이 서버는 게임 규칙을 모른다. 버전·습격·총기 같은 게임 통계는 게임별 분석 서버(별도 저장소)가 맡는다.

## 엔드포인트

| 엔드포인트 | 인증 | 성공 응답 | 설명 |
| --- | --- | --- | --- |
| `POST /api/logs` | 필요 | 202 `{"queued":true}` | 로그 업로드. 수신함에 저장만 하고 처리는 백그라운드 |
| `GET /health` | 불필요 | 200 `ok` | 생존 확인 |
| `GET /api/months` | 필요 | 200 JSON | 월 목록 + 월별 집계(세션·로그·경고·오류·예외 합계) |
| `GET /api/sessions?month=` | 필요 | 200 JSON | 월별 세션 목록. `q`(ID·플랫폼·버전 부분 일치), `onlyIssues=true`(문제 세션만), `sort=date\|errors\|total` |
| `GET /api/sessions/{id}` | 필요 | 200 JSON | 세션 메타 + 로그 항목. `levels`(쉼표 구분), `category`, `scene`, `q`(메시지·데이터·스택 검색), `offset`, `limit`(기본 500, 최대 2000). 응답에 플레이 지표(`metrics`)와 파생 지표(`derived`) 포함 |
| `GET /api/metrics?month=` | 필요 | 200 JSON | 월 전체 세션의 지표 합산 + 파생 지표(명중률 등) 계산 |
| `GET /api/sessions/{id}/csv` | 필요 | 200 `text/csv` | 세션 CSV 내려받기 |
| `GET /api/sessions/{id}/raw` | 필요 | 200 `application/gzip` | 수신 원문 gzip 내려받기 |
| `DELETE /api/sessions/{id}` | 필요 | 200 JSON | 세션 파일을 휴지통으로 옮기고 요약 행 삭제(없으면 404) |
| `DELETE /api/months/{yyyy-MM}` | 필요 | 200 JSON | 월 전체 세션을 휴지통으로 옮기고 월 요약 삭제(없으면 404) |
| `GET /api/trash` | 필요 | 200 JSON | 휴지통 목록(삭제 시각·자동 삭제 예정 시각·삭제 전 요약 행) |
| `POST /api/trash/{id}/restore` | 필요 | 200 JSON | 휴지통 세션 복원(없으면 404, 같은 세션 파일이 이미 있으면 409) |
| `DELETE /api/trash/{id}` | 필요 | 200 JSON | 휴지통 세션 영구 삭제(없으면 404) |
| `DELETE /api/trash` | 필요 | 200 JSON | 휴지통 비우기 |
| `GET /api/summary/{yyyy-MM}.csv` | 필요 | 200 `text/csv` | 월별 요약 CSV 다운로드(없거나 형식이 틀리면 404) |
| `GET /api/downloads/months/{yyyy-MM}.csv?project=&excludeEditor=true` | 필요 | 200 `text/csv` | 월 전체 세션 CSV를 `session_id` 열을 붙여 하나로 합친 통합 CSV 다운로드(`excludeEditor=true`면 에디터 세션 제외, 받을 파일이 없으면 404). 프로젝트 열람 키면 그 프로젝트로 고정됨 |
| `GET /api/downloads/months/{yyyy-MM}.zip?format=csv\|raw&project=&excludeEditor=true` | 필요 | 200 `application/zip` | 월 전체 로그 일괄 다운로드. `format=csv`(기본)는 세션별 CSV, `format=raw`는 세션별 원문 gzip 파트를 ZIP에 담음(`excludeEditor=true`면 에디터 세션 제외, 맨 앞에 `_manifest.txt` 포함, 받을 파일이 없으면 404) |
| `GET /dashboard` | 불필요 | 200 `text/html` | 브라우저 열람 대시보드. `/`는 `/dashboard`로 리디렉션 |
| `GET /api/export/index` | 필요 | 200 JSON | 분석 서버용 세션 목록. 세션 ID와 마지막 변경 시각(updatedUtc, 통합 CSV·메타·지표 중 가장 늦은 시각) |
| `GET /api/export/sessions/{id}/csv` | 필요 | 200 `text/csv` | 분석 서버용 세션 통합 CSV |
| `GET /api/export/sessions/{id}/meta` | 필요 | 200 JSON | 분석 서버용 세션 메타(앱 버전·플랫폼·시작/종료 시각) |
| `GET /api/export/sessions/{id}/metrics` | 필요 | 200 `text/csv` | 분석 서버용 세션 지표 CSV |

인증은 `X-Api-Key` 헤더 하나다. 키는 역할별로 나뉜다: 업로드 키는 `POST /api/logs`만, 열람 키는 조회·내보내기만, 관리 키는 나머지 변경 호출까지 쓸 수 있다. 키가 맞지 않으면 401, 키는 맞지만 역할이 모자라면 403이다.

프로젝트 열람 키(`ProjectReadKeys`)는 조회 범위가 그 프로젝트로 고정된다. 목록·월·지표·내보내기 목록의 `project` 값은 무시되고, 다른 프로젝트 세션의 상세·CSV·원문·내보내기 파일은 404, 여러 프로젝트가 섞인 월 요약 CSV는 403이다. `/api/projects` 응답의 `scope`에 프로젝트 이름이 담기고, GM 툴은 이때 "전체 프로젝트"를 숨긴다.

키 배치 권장: 관리 키는 운영자만, 공용 열람 키(`ReadApiKey`)는 분석 서버의 `IngestApiKey`로만 쓰고, 프로젝트 팀에는 업로드 키와 프로젝트 열람 키만 준다. 프로젝트 업로드 키가 관리 키와 같으면 기동 시 거부(`ArgumentException`)되며, 공용 `UploadApiKey`를 비워 두면 관리 키가 공용 업로드까지 겸하므로 기동 로그에 안내가 남는다. `?key=` 쿼리 인증은 `GET` 다운로드 경로(`/api/sessions/*/csv|raw`, `/api/summary/*.csv`, `/api/export/sessions/*/*`)에서만 허용되며, 변경·목록 API에서는 반드시 `X-Api-Key` 헤더를 써야 한다(GM 툴 다운로드는 헤더 기반 Blob 방식을 사용한다). `/health`와 `/dashboard` 페이지 자체는 예외고, 대시보드가 부르는 `/api` 호출은 전부 검사한다.

```bash
# 월 목록과 세션 검색
curl -H "X-Api-Key: $LOGKIT_READ_KEY" http://localhost:5000/api/months
curl -H "X-Api-Key: $LOGKIT_READ_KEY" "http://localhost:5000/api/sessions?month=2026-10&onlyIssues=true&sort=errors"

# 세션 상세 — Error·Exception만, '보스' 포함 항목 최대 100건
curl -H "X-Api-Key: $LOGKIT_READ_KEY" \
  "http://localhost:5000/api/sessions/s1234abcd-2026101401?levels=Error,Exception&q=%EB%B3%B4%EC%8A%A4&limit=100"

# 세션 삭제, 월 전체 삭제
curl -X DELETE -H "X-Api-Key: $LOGKIT_ADMIN_KEY" http://localhost:5000/api/sessions/s1234abcd-2026101401
curl -X DELETE -H "X-Api-Key: $LOGKIT_ADMIN_KEY" http://localhost:5000/api/months/2026-10

# 요약 열람
curl -H "X-Api-Key: $LOGKIT_READ_KEY" http://localhost:5000/api/summary/2026-10.csv
```

## 대시보드 (GM툴)

`http://localhost:5000/`을 열면 로그 열람 화면이 나온다. 외부 프레임워크 없이 서버가 단일 HTML을 직접 서빙한다.

- **연결**: 첫 화면에서 API 키를 입력하면 localStorage에 저장되어 이후 자동 연결된다.
- **월 선택**: 월별 집계(세션·로그·경고·오류·예외 합계)를 카드로 표시한다.
- **세션 목록**: 최신순/오류순/로그 많은순 정렬, ID·플랫폼·버전 검색, 문제 세션만 보기. 행을 클릭하면 상세가 열린다.
- **세션 상세**: 레벨(Info~Exception) 체크박스, 카테고리·씬·텍스트 필터, 500건 단위 페이지 이동. 항목 행을 클릭하면 메시지 전문·dataJson(정렬됨)·스택트레이스가 펼쳐진다. 하단에 플레이 지표 표와 파생 지표(명중률 등)가 나온다.
- **월 지표**: 세션 목록 위에 그 달 전체 지표 합계와 파생 지표(공격 명중률 등)가 표시된다(`/api/metrics`).
- **내려받기/삭제**: 세션 CSV·raw gzip 내려받기, 월 전체 통합 CSV·CSV ZIP·RAW ZIP 일괄 내려받기, 세션 삭제, 월 전체 삭제(월 키 입력 확인). 삭제한 세션은 휴지통으로 가며
  휴지통 버튼에서 복원·영구 삭제·비우기를 한다. 휴지통 항목은 7일(TrashRetentionDays) 뒤 자동으로 영구 삭제된다.

## 대시보드가 없어도 되는 이유

같은 기능을 전부 API로 제공한다. 대시보드는 API를 부르는 단일 페이지일 뿐이라, 사내 위키에 위 curl 예시를 붙여두고 API로만 쓰는 팀은 브라우저 없이 운영해도 된다.

### 업로드 요청 형식

- 본문: gzip 압축(`Content-Encoding: gzip`) 또는 평문 JSON. 요청 단계에서는 크기(413)와 빈 본문(400)만 검사한다.
- 클라이언트는 5초마다 새로 쌓인 로그를 다음 `partIndex`로 보낸다. 한 파트는 최대 20,000건 또는 4MB(압축 전)다.
- 깨진 gzip·JSON, 잘못된 sessionId·partIndex는 처리기가 `data/inbox/failed/`로 옮기고 경고 로그를 남긴다(클라이언트는 이미 202를 받았다).
- JSON 구조 (`UploadBatch`):

| 필드 | 설명 |
| --- | --- |
| sessionId | 파일명으로 쓰인다. 영문·숫자·점·하이픈·밑줄만 허용(형식이 틀리면 failed로 이동) |
| startedAtUtc / endedAtUtc | 세션 시작·종료 시각(ISO 8601 UTC) |
| appVersion / unityVersion / platform / isEditor | 실행 환경 정보 |
| endedCleanly | 정상 종료 여부. 중간 파트는 false, 정상 종료 시 마무리 파트만 true. 한 파트라도 true면 세션이 정상 종료로 남는다 |
| truncated | 클라이언트가 일부 로그를 버렸는지 여부. 세션 상한이 없어진 v0.3.0부터 항상 false |
| partIndex | 0부터의 파트 번호(999999까지). 실패한 파트는 같은 번호로 다시 보낸다(그사이 쌓인 줄이 더해질 수 있다) |
| metrics[] | 플레이 지표. key·count·sum. 비어 있으면 서버의 기존 지표를 유지 |
| entries[] | timestampUtc, level, category, scene, message, dataJson, stackTrace |

- 동일 `partIndex` 재전송은 해당 파트 파일을 교체한다(멱등). 처리기가 하나라 도착순으로 처리되며 나중에 온 것이 남는다.
- 응답 본문은 `{"queued":true}`뿐이다. 처리 결과는 서버 콘솔의 `processed session=...` 줄과 대시보드에서 확인한다.

## 저장 구조

```
{DataPath}/
├─ sessions/{sessionId}.csv           파트를 병합한 통합 로그 전문. 행 단위 길이 제한 적용
├─ sessions/{sessionId}.p0000.csv     파트별 원본 행(재전송 멱등성의 기준). 헤더 없음
├─ inbox/{틱}_{순번}.json.gz          처리 대기 수신 본문. 처리 후 삭제(서버가 꺼져도 남아 다음 기동에 처리)
├─ inbox/failed/                      처리할 수 없었던 수신 본문
├─ sessions/{sessionId}.meta.json     세션 헤더(시각·버전·플랫폼 등). 종료 시각은 최댓값, 정상 종료는 OR로 합침
├─ sessions/{sessionId}.metrics.csv   플레이 지표(key,count,sum). 지표가 있는 업로드에서만 갱신
├─ summary/{yyyy-MM}.csv              월별 집계. sessionId 키 upsert (시작시각·지속시간·레벨 카운트·에디터 여부 등)
├─ raw/{sessionId}.p0000.jsonl.gz     파트별 수신 원문. KeepRawJsonl=false면 미저장, RawRetentionDays 경과 시 기동 중 삭제
└─ trash/{sessionId}/                 삭제한 세션. sessions/·raw/ 아래 원래 파일과 trash.json(삭제 시각·요약 행). TrashRetentionDays 경과 시 영구 삭제
```

- `/api/sessions/{id}/raw`는 파트 gzip을 다중 멤버 gzip으로 이어 붙여 돌려준다(`gzip -d`로 그대로 해제된다).
- 구버전 단일 파일 세션(`{id}.csv`, `{id}.jsonl.gz`)도 조회·삭제·만료 정리가 그대로 동작한다.

- CSV는 RFC 4180 규칙으로 이스케이프하고 개행은 CRLF로 정규화한다. 메시지·dataJson·스택트레이스는 길이 상한을 잘라낸다.
- 같은 파일에 대한 동시 쓰기는 파일 단위 세마포어로 직렬화하고, 임시 파일 쓰기 후 교체(atomic write)로 저장한다.

## 다른 PC에 상시 배포

1. `dotnet publish -c Release -o publish` 후 `publish/`를 대상 PC의 설치 디렉터리(`<INSTALL_DIR>`)로 복사.
2. `appsettings.json`의 `DataPath`를 절대 경로로 지정(작업 디렉터리 의존 제거).
3. 자동시작: 시작 레지스트리(HKCU Run) 또는 예약 작업으로 `deploy/launch.vbs`(숨김 실행 런처)를 실행. 레지스트리 등록 파일은 `deploy/logserver-autostart.reg`이며, 경로는 `<INSTALL_DIR>\\launch.vbs`처럼 역슬래시를 두 번(`\\`) 써서 적는다.
4. 방화벽: 포트 5000 인바운드 허용 규칙 추가. **exe 최초 실행 시 Windows가 만드는 프로그램 단위 차단 규칙이 포트 허용보다 우선하므로, 접속이 안 되면 차단 규칙(LogServer) 존재 여부를 먼저 확인하고 제거한다.**

## 유의사항

- HTTP 평문 통신이다. 외부 공개 서버라면 리버스 프록시 + HTTPS 구성과 키 관리를 강화한다. `?key=` 쿼리는 서버 접근 로그에 남을 수 있으니 가능하면 헤더 인증을 쓴다.
- 수신 로그의 스택트레이스에 클라이언트 PC의 사용자명이 포함될 수 있다.
- 대시보드와 API에 로그 수정 기능은 없다. 삭제는 세션 단위·월 단위만 지원한다.

## 분석 서버 연동 (내보내기 API)

분석 서버는 이 서버의 `GET /api/export/index`를 주기적으로 읽어, 바뀐 세션의 CSV·메타·지표만 자기 미러로 복사한다.
수신 서버는 분석 서버의 존재를 알지 못하며, 같은 내보내기 API를 여러 분석 서버가 함께 읽어도 된다.
분석 서버 구성은 게임별 분석 서버 저장소의 README를 본다.
