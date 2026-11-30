# Agent Usage Monitor

- 이 저장소는 개인 PC에서만 실행되는 로컬 도구다. 외부 주소에 바인딩하거나 사용량 데이터를 업로드하지 않는다.
- 외부 요청은 플랜 사용량 조회 두 가지뿐이다: Claude(`api.anthropic.com`)와 AGY(`daily-cloudcode-pa.googleapis.com`). 토큰(Claude CLI 자격 증명 파일, agy의 Windows 자격 증명 `gemini:antigravity`)은 읽기만 하고 갱신·기록·복사하지 않는다. agy 자격 증명에서는 access token과 만료 시각만 꺼낸다. 예외로 agy 토큰이 만료 직전이면 `agy models`를 실행해 agy가 스스로 갱신하게 한다(10분에 한 번까지, 설정 `agyAutoRenew`가 켜져 있을 때만; 기본값 꺼짐). 모니터가 refresh token을 직접 쓰지는 않는다.
- 원본 Codex/Claude JSONL은 항상 읽기 전용으로 취급한다.
- `codex-auto-review`는 사용자 합계에서 제외한다.
- 세션 귀속은 시간 추정보다 `session_id`, `parent_thread_id`, `turn_id`를 우선한다. Claude는 같은 `message.id`가 스트리밍 중 여러 줄로 기록되므로 최대 사용량 한 건만 센다.
- 제공자별 파서는 `src/parsers/`에 두고 `{ provider, createState, parse }` 인터페이스를 따른다.
- 작업 표시줄 표시기(`taskbar/`)는 `/api/taskbar`를 읽고, 수동 새로고침 때만 `POST /api/refresh`를, AGY 자동 갱신 스위치를 바꿀 때만 `PUT /api/settings`를 부른다. 응답 필드를 바꾸면 `UsageSnapshot.cs`도 함께 확인한다.
- 변경 후 `npm test`와 실제 `/api/health`, `/api/turns`, `/api/taskbar` 응답을 검증한다.
