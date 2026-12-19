# Steam 출시용 개인정보처리방침 템플릿 (Privacy Policy Template — EN / KO)

> **사용 방법**: 아래 `[대괄호]` 항목만 본인 게임 정보로 바꾼 뒤 GitHub Pages · Notion 공개 페이지 · itch.io · 자체 웹페이지에 게시하고, 그 URL을 **Steamworks → Store Page → Basic Info → Privacy Policy URL**에 등록하세요.
> *(본 템플릿은 `LogKit v0.8.1+` + `PostHog` 조합의 인디 게임 실무 참고용이며 법률 자문이 아닙니다.)*
>
> **참고 (`LogKit v0.9.0+` 로컬 전용 모드 `LOGKIT_RELEASE_BACKEND=local`)**: 릴리스 빌드를 `local` 모드로 출시하는 경우 외부 서버·PostHog로 **0바이트만 전송(완전 오프라인)** 되며 익명 추적 ID(`LogKit.AnonymousId`)도 생성하지 않습니다. 로컬 진단 로그(`Application.persistentDataPath/Logs/Local/`)는 사용자 PC에만 보관되고 사용자 계정 경로·SteamID64·IPv4·인증 토큰 등이 자동 마스킹되며, 사용자가 직접 오류 제보로 파일을 첨부해 보낼 때만 개발자에게 전달됩니다.

---

## 출시 전 3분 체크리스트

1. **PostHog IP 폐기 활성화**: PostHog 대시보드 → `Settings` → `Project` → **`Discard client IP data` = ON** (켜두면 PostHog 서버에 유저 IP를 저장하지 않습니다.)
2. **PostHog 과금 상한 확인**: 카드 미등록(Free 플랜) 유지 또는 `Settings` → `Billing` → **Billing Limit** 설정.
3. **게임 첫 실행 동의 팝업 연결** (`LogKit v0.8.1` 기본값: 동의 전 0바이트 전송):
   ```csharp
   using LogKit;

   // 첫 실행 시 동의 선택 이력이 없으면 팝업 표시
   if (!GameLogger.HasConsentDecision)
   {
       ShowTelemetryConsentPopup(
           onAccept: () => GameLogger.SetTelemetryEnabled(true),
           onDecline: () => GameLogger.SetTelemetryEnabled(false)
       );
   }

   // 게임 설정 화면 토글
   telemetryToggle.isOn = GameLogger.IsTelemetryEnabled;
   telemetryToggle.onValueChanged.AddListener(GameLogger.SetTelemetryEnabled);
   ```

---

## 첫 실행 동의 팝업 문구 예시

### 한국어 (KO)
- **제목**: 익명 플레이 데이터 및 오류 보고 안내
- **본문**:
  > 게임 밸런스 개선과 오류 수정을 위해 익명 플레이 지표(진행도, 버전, OS)와 크래시·오류 로그를 수집합니다.
  > 이름, 이메일, Steam ID, IP 주소 등 개인을 식별할 수 있는 정보는 수집하지 않으며, 언제든 게임 설정에서 끌 수 있습니다.
- **버튼**: `[동의하고 시작]` / `[거부하고 시작]` · *(링크: 개인정보처리방침 보기)*

### English (EN)
- **Title**: Anonymous Gameplay & Crash Reporting
- **Body**:
  > Help us improve game balance and fix bugs by sharing anonymous gameplay metrics (progression, game version, OS) and crash/error reports.
  > We do not collect your name, email, Steam ID, or IP address, and you can change this anytime in Settings.
- **Buttons**: `[Accept & Play]` / `[Decline & Play]` · *(Link: View Privacy Policy)*

---

# Privacy Policy (English)

**Effective Date:** `[YYYY-MM-DD]`
**Game:** `[Game Title]`
**Developer:** `[Studio / Developer Name]`
**Contact:** `[support@example.com]`

## 1. Overview
`[Studio / Developer Name]` ("we", "us") respects your privacy. This Privacy Policy explains what limited, anonymous telemetry data `[Game Title]` collects **only if you explicitly opt in**, how we use it, and how you can turn it off at any time.

## 2. Information We Collect (Opt-In Only)
By default, `[Game Title]` does **not** transmit telemetry data until you choose to opt in on the first-launch consent prompt or in the in-game Settings menu.

If you opt in, we collect only the following anonymous, non-personal data:
- **Gameplay & Balance Telemetry**: Session start/end timestamps, session duration, gameplay milestones, progression summaries, and aggregated gameplay metrics.
- **Error & Crash Reports**: Error types, error messages, and stack traces to help us identify and fix bugs. Local file paths containing operating system usernames are automatically redacted on your device before transmission.
- **Technical Environment**: Game version, Unity engine version, and operating system/platform (e.g., Windows, Linux/SteamOS, macOS).
- **Random Anonymous Identifier**: A locally generated random UUID stored in your local game settings solely to group events from the same installation. This identifier is not linked to your identity and is deleted from your device immediately if you opt out.

## 3. Information We Do NOT Collect
We do **not** collect:
- Your real name, email address, home address, or phone number
- Your Steam ID, Steam username, or Steam friends list
- Payment or billing information
- User profiles or cross-app tracking identifiers (person profile processing is explicitly disabled)
- Client IP addresses (PostHog IP discarding is enabled so IP addresses are not stored)

## 4. How We Use the Data
We use this anonymous data strictly to:
- Detect, diagnose, and fix crashes and software bugs
- Measure game balance, difficulty curves, and progression pacing
- Improve gameplay stability and performance across game updates

We do **not** sell, rent, or share this data for advertising or marketing purposes.

## 5. Third-Party Service Provider
If you opt in, anonymous telemetry and error events are processed by **PostHog Inc.** (`[US Cloud (us.i.posthog.com) / EU Cloud (eu.i.posthog.com)]`) solely as our analytics and error-tracking processor.
- PostHog Privacy Policy: https://posthog.com/privacy

## 6. Data Retention
Anonymous telemetry and error data are retained only as long as necessary to maintain and balance `[Game Title]` (up to `[12 months]`), after which they are deleted or kept only in aggregated statistical form.

## 7. Your Choices & Rights (GDPR / CCPA / Global)
- **Opt-In / Opt-Out Anytime**: You can decline telemetry on first launch or turn it off at any time in `[Game Title]` → `Settings`. Turning telemetry off stops all transmission immediately and deletes the local anonymous UUID from your device.
- **Inquiries & Requests**: Because we do not collect personally identifiable information or link telemetry to your Steam account, we cannot identify an individual player from our analytics database. For any privacy questions or requests, please contact us at `[support@example.com]`.

## 8. Children's Privacy
`[Game Title]` does not knowingly collect personal information from children under the age of 13 (or the applicable digital age of consent in your jurisdiction).

## 9. Changes to This Policy
We may update this Privacy Policy when the game or our telemetry practices change. Updates will be posted on this page with a revised Effective Date.

---

# 개인정보처리방침 (한국어)

**시행일:** `[YYYY-MM-DD]`
**게임명:** `[게임 이름]`
**개발사/운영자:** `[스튜디오 / 개발자 이름]`
**문의처:** `[support@example.com]`

## 1. 개요
`[스튜디오 / 개발자 이름]`(이하 "개발사")은 이용자의 개인정보를 소중히 여깁니다. 본 방침은 `[게임 이름]`이 **이용자가 명시적으로 동의한 경우에 한해** 수집하는 최소한의 익명 텔레메트리 및 오류 데이터, 이용 목적, 그리고 거부 방법을 안내합니다.

## 2. 수집하는 정보 (사전 동의 시에만 수집)
`[게임 이름]`은 첫 실행 동의 화면이나 게임 내 설정에서 이용자가 동의하기 전까지 어떠한 텔레메트리 데이터도 전송하지 않습니다.

이용자가 동의한 경우에만 아래의 익명·비식별 정보를 수집합니다.
- **게임플레이 및 밸런스 지표**: 세션 시작/종료 시각, 플레이 시간, 진행 마일스톤, 런/성장 요약 등 집계용 플레이 지표
- **오류 및 크래시 보고**: 버그 수정을 위한 오류 유형, 오류 메시지, 스택트레이스(전송 전 기기 내에서 운영체제 사용자명이 포함된 로컬 경로를 자동 마스킹 처리)
- **실행 환경 정보**: 게임 버전, Unity 엔진 버전, 운영체제/플랫폼 종류(Windows, SteamOS/Linux, macOS 등)
- **임의 익명 식별자**: 동일 설치 환경의 이벤트를 묶기 위해 기기 로컬에 생성되는 무작위 UUID(이용자 신원과 연결되지 않으며, 동의 철회 시 기기에서 즉시 삭제)

## 3. 수집하지 않는 정보
개발사는 다음 정보를 수집하지 않습니다.
- 실명, 이메일, 주소, 전화번호 등 개인식별정보
- Steam ID, Steam 닉네임, 친구 목록 등 플랫폼 계정 정보
- 결제·청구 정보
- 개인 프로필 데이터(개인 프로필 생성 기능 비활성화)
- 클라이언트 IP 주소(PostHog IP 폐기 설정을 통해 저장하지 않음)

## 4. 이용 목적
수집된 익명 데이터는 오직 다음 목적으로만 사용됩니다.
- 크래시 및 소프트웨어 버그 탐지·수정
- 게임 난이도, 성장 곡선 및 밸런스 개선
- 업데이트별 안정성 및 성능 개선

개발사는 수집된 데이터를 광고·마케팅 목적으로 사용하거나 제3자에게 판매·제공하지 않습니다.

## 5. 처리 위탁 (국외 이전 안내)
이용자가 동의한 경우, 익명 텔레메트리 및 오류 로그는 분석·오류 추적 처리를 위해 아래 수탁사에 전송·보관됩니다.
- **수탁사**: PostHog Inc. (`[미국 클라우드 (us.i.posthog.com) / 유럽 클라우드 (eu.i.posthog.com)]`)
- **위탁 업무**: 익명 게임 이벤트 통계 집계 및 오류 로그 추적
- **PostHog 개인정보처리방침**: https://posthog.com/privacy

## 6. 보유 및 이용 기간
수집된 익명 데이터는 게임 운영 및 밸런스 개선 목적 달성에 필요한 기간(최대 `[12개월]`) 동안 보관하며, 기간 경과 후 파기하거나 개인을 알 수 없는 통계 형태로만 유지합니다.

## 7. 이용자의 권리 및 동의 철회 방법
- **언제든 거부·철회 가능**: 첫 실행 시 거부할 수 있으며, 동의한 뒤에도 `[게임 이름]` → `설정` 메뉴에서 언제든 끌 수 있습니다. 끄는 즉시 모든 전송이 중단되고 기기에 저장된 임의 익명 UUID도 삭제됩니다.
- **문의**: 개발사는 개인을 식별할 수 있는 정보나 Steam 계정 연동 정보를 수집하지 않으므로 개별 이용자를 특정할 수 없습니다. 개인정보 관련 문의는 `[support@example.com]`으로 연락해 주세요.

## 8. 방침의 변경
본 방침이 변경되는 경우 변경 사항과 시행일을 본 페이지에 공지합니다.
