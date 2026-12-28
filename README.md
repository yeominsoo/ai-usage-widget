# AI 사용량 위젯 (Windows)

Antigravity, GPT(Codex), Claude의 남은 사용량을 바탕화면 플로팅 카드와 시스템 트레이에서 실시간 확인하는 Windows 위젯입니다.

## 다운로드 및 배포 방법

- **받는 사람(일반 사용자)**: GitHub [Releases](https://github.com/yeominsoo/ai-usage-widget/releases)에서 `AiUsageWidget-win-x64.zip`을 다운로드해 압축을 풀면 바로 사용할 수 있습니다.
  - `.NET`과 `Node.js` 설치 없이 바로 실행되는 단일 EXE로 패키징되어 있습니다.
  - ZIP 안에 비개발자용 그림 안내서(`사용설명서.html`)와 요약 텍스트(`README.txt`)가 함께 들어 있습니다.
  - 개인 설정은 `%LOCALAPPDATA%\AiUsageWidget`에 별도 저장되므로 ZIP에는 개인 정보나 로그인 토큰이 포함되지 않습니다.
- **새 버전 빌드 / 자동 업데이트 배포 (관리자)**:
  - 로컬 패키징: [package.bat](package.bat) 실행 -> `dist\AiUsageWidget-win-x64.zip` 생성
  - GitHub 자동 릴리스 및 자동 업데이트: `v1.0.1` 같은 태그를 push하면 `.github/workflows/release.yml`이 자동으로 해당 버전으로 EXE/ZIP을 빌드해 Releases에 올리며, 사용자 위젯에 `[지금 업데이트]` 버튼이 자동으로 표시됩니다.

## 받는 사람 최초 사용 순서 (초보자 안내)

ZIP을 푼 뒤 `사용설명서.html`을 더블 클릭하면 그림과 함께 볼 수 있습니다. 핵심 순서는 아래 3단계입니다.

1. **고정 폴더에 압축 풀기**: 다운로드 폴더 대신 `C:\AiUsageWidget`처럼 계속 둘 폴더에 풉니다.
2. **위젯 실행**: `AiUsageWidget.exe`를 더블 클릭합니다. (파란 Windows 보호 창이 뜨면 `추가 정보` -> `실행`)
3. **로그인**: 로그인이 안 된 서비스만 카드 안의 `[로그인]` 버튼을 눌러 로그인하면 Antigravity / GPT / Claude 모두 바로 실시간 표시됩니다.

## 기술 메모 (개발자 참고)

- **Antigravity**: 공식 `agy usage --json` 조회, 미로그인 시 `agy login --status` 감지 후 `agy login` 실행.
- **GPT (Codex)**: 공식 `codex app-server --stdio` JSON-RPC(`account/rateLimits/read`) 조회, 미로그인 시 `codex login status` 감지 후 `codex login` 실행.
- **Claude**: 공식 `claude -p "/usage" --no-session-persistence --tools "" --safe-mode --output-format json`으로 토큰 소모 0 / API 비용 0 상태에서 실시간 5h / 7d / 모델별 한도 직접 조회(웹/데스크톱 앱 사용량도 즉시 반영). 실패 시 로컬 `statusLine` 캐시 fallback 지원.
