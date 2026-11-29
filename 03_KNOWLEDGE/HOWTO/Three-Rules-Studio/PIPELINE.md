# Glass Trials — 제작, 재현, 검증

실제 검증: 2026-11-30 01:51 KST · 작성: Codex · [사용법·결과](README.md) · [출처·조사](REFERENCES.md)

## 실제 제작 흐름

| 구성 | 이 작업에서 한 일 | 확인 범위 |
|---|---|---|
| [Node.js](https://nodejs.org/en) 24.16.0 | 결정적 물리, 충돌/특수효과 이벤트·정확한 WAV 생성 | 두 레인 9층 완주, 30fps 물리 1,020프레임, 2초 정지 검증 |
| [Canvas + GSAP Timeline](https://gsap.com/docs/v3/GSAP/Timeline/) | 두 레인 2D, 위치 보간·잔상, 진행과 충전/게이트, 사건 중심 효과 | 34초 타임라인의 시작·본 경기·결말을 렌더. 화면/카메라 회전 없음 |
| [HyperFrames](https://github.com/heygen-com/hyperframes) | HTML 합성을 1080×1920·60fps 영상으로 캡처 | PC에서 headless Chromium, 렌더 워커 2개, 세 편 순차 실행 |
| [FFmpeg/ffprobe](https://ffmpeg.org/ffprobe.html) | 원본 영상 + 창작 WAV를 H.264/AAC MP4로 합치고 전 구간 디코딩 | 34초·2,040프레임·AAC 2채널·48kHz 확인, 진짜 영상 프레임에서 JPG 생성 |
| ProjectBridge | 지정된 Windows 경로 읽기·쓰기·백그라운드 작업·검증 회수 | 설치/연결 설명과 이번 실제 결과는 별개. GitHub 기록은 별도로 확인한다 |

합성 오디오는 인트로 표시, 충돌, 유리 파편, 증식/충전, 연쇄/관통, 게이트, 결승·폭죽을 화면 이벤트에 맞춰 만든다. 01=142 BPM, 02=136 BPM, 03=120 BPM. 03의 기준 박은 출발부터 물리 프레임 15개마다 오며, 행마다 실제 열림 위치/폭이 다르다. 목소리·시판 음악·클라우드 이미지/영상 생성은 사용하지 않았다.

## 재현에 필요한 폴더와 기준

1. Windows 로컬 결과 묶음의 `lab-engine.js`가 물리와 이벤트를 만들고 `lab-build.js`가 `race-template.html`과 로컬 GSAP를 합성·오디오로 준비한다. 플레이어 원본은 `Compare-Test-Clips.html`이다.
2. 인계 로컬 구조는 `Three-Rules-Studio/experiments/Variant-Lab-20261130/` 및 기본 도구의 `assets/gsap.min.js`. Node/FFmpeg/ffprobe가 명령 경로에 있고 기존 HyperFrames 설치가 필요하다. 전문 도구는 재생만 할 사용자에게는 필요 없다.
3. 재생용 복사본과 작업용 사본을 분리한다. 개발 시 **새 복사본**에서 `lab-render.ps1 -Only prepare`로 데이터와 음원을 만들고, `-Only swarm-charge`, `-Only chain-pierce`, `-Only beat-gates`로 각각 내보낸다. 준비와 세 편 전체를 순차로 처리하려면 결과가 비어 있는 복사본에서 `-Only all`. 이전 완성 파일을 덮어쓰지 않도록 제공 스크립트는 완성 이름이 있으면 멈춘다.
4. 검증 원본은 로컬의 `Trial-Results.json`, 변형별 `result.json`과 `verified.json`. `Picture.mp4`와 합성용 WAV·프레임 데이터는 재생용 완성 MP4와 구분한다.

| ID | 최종 배치 시드 | 완주 시간 왼쪽 / 오른쪽 | 체크 포인트 |
|---|---:|---|---|
| `swarm-charge` | 45620 | 25.567 / 25.233초 | 9회 증식·17회 충전, 실제 리드 교대 5회 |
| `chain-pierce` | 57409 | 25.900 / 26.100초 | 인접 타격 24회, 같은 공의 다음 층 관통 도착 8회, 이월 피해 736 |
| `beat-gates` | 14773 | 25.767 / 26.267초 | 47회 문 열림, 강화 타격 21회, 닫힌 문 무피해 반동 58회 |

완주 시간은 2초 대기를 뺀 값이다. 위 설정을 시험 세트로 고정했고, 재생할 때 팀 승률을 맞추거나 도중에 점수를 보정하지 않는다. 시드·강도·팀별 고정 보정값은 로컬 엔진의 `PRESETS` / `TUNING`에서 확인한다.

## 산출물 확인

| 파일 | 크기(바이트) | SHA-256 |
|---|---:|---|
| `01-Swarm-vs-Charge.mp4` | 9,617,159 | `fcf24c5b0e569badbc6556a900e162e682e606be9c87db70a604220846e3c9d1` |
| `02-Chain-vs-Pierce.mp4` | 6,693,065 | `d95be0bd2b117fa63598991cb1fff6bd90605a23683b6aa7cfea7020aa8c33fa` |
| `03-On-Beat-vs-Free-Run.mp4` | 7,059,490 | `08955c98a52b31366c9eefa7dbc1dcfb4270cbf068022b256d1bd47e32b3c4d9` |

- 디코딩은 세 파일의 영상 트랙과 음성 트랙 모두에 수행했다.
- 채널 비트레이트와 인코더가 달라지면 재내보낸 MP4 해시는 다를 수 있다. 물리 확인은 시드·완주 프레임·이벤트 수로 비교한다.
- 검증 범위는 로컬 생성을 재현하고 파일을 재생할 수 있는지까지다. 실제 플랫폼 업로드, 권리 검수, 성과·조회수, 다른 AI의 수신/적용은 확인하지 않았다.
