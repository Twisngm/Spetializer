# Spatializer 비교 테스트

현재 `Demo Spatializer`, Steam Audio 4.8.1의 내장 HRTF, Unity Native Audio Plugin SDK 원본 HRTF 예제를 같은 Unity Standalone 조건에서 계측한다. 각도별로 좌우 채널에 분배되는 레벨, 이동 중 출력 변화, 동시 음원 수에 따른 DSP CPU를 기록한다. 세 렌더러는 동일한 테스트 씬에서 각각 실행한다. [Steam Audio 소스 설정](https://valvesoftware.github.io/steam-audio/doc/unity/source.html) · [Unity Audio Spatializer SDK](https://docs.unity3d.com/6000.0/Documentation/Manual/AudioSpatializerSDK.html)

## 측정 보고서

- [2026년 12월 16일 공간음향 비교 결과](../../Docs/SpatializerComparison/2026-12-16/report.md)

## 실행

Windows x64, Python 3.11 이상, Unity `6000.0.73f1` 및 Windows Standalone Build Support, 활성화된 Unity 라이선스와 오디오 출력 장치가 필요하다. 저장소 루트에서 다음 명령을 실행한다.

```powershell
python .\Spatializer\Tests\SpatializerComparison\run_comparison.py `
  --unity 'C:\Unity Versions\6000.0.73f1\Editor\Unity.exe' --download
```

첫 실행의 `--download`는 [Steam Audio 4.8.1 Unity 패키지](https://github.com/ValveSoftware/steam-audio/releases/tag/v4.8.1)와 [Unity Native SDK 원본 DLL](https://github.com/Unity-Technologies/NativeAudioPlugins/tree/bc7893edbba4c8a592777e590e34f21a11d762b4)을 `.work/dependencies/`에 저장하고 SHA-256을 확인한다. 이미 다운로드했으면 캐시를 사용한다. 로컬 파일은 `--steam-package <공식 ZIP 또는 SteamAudio.unitypackage>`와 `--sdk-dll <공식 Win64 AudioPluginDemo.dll>`로 전달할 수 있다. 입력 파일의 SHA-256은 `run.json`에 남는다.

| 인자 | 용도 |
|---|---|
| `--renderer current unity-sdk steam` | 렌더러와 실행 순서 선택 |
| `--buffer 1024 256` | 기본 1024 프레임에 256 프레임 조건 추가 |
| `--mode signal` / `--mode cpu` | 각도·이동 또는 동시 재생 부하만 측정. 기본은 전체 |
| `--cpu-repeats 1` | 단회 검증. 기본은 각 조건 3회 |
| `--cpu-voices 1 32` | 지정한 동시 재생 조건만 측정. 기본은 1·8·16·32개 |

실행마다 `.work/`에 렌더러와 버퍼별 임시 Unity 프로젝트 및 빌드를 생성한다. 현재 DLL과 SDK 원본 DLL은 Unity에 같은 이름으로 등록되므로 각 프로젝트에는 해당 렌더러만 설치한다. 개발용 씬과 프로젝트 오디오 설정은 작업 프로젝트 밖에 있다.

## 공통 설정

- 48 kHz, 스테레오, 거리 2 m, 리스너는 원점에서 Unity의 `+Z`를 향한다. 양의 방위각은 오른쪽, 양의 고도각은 위쪽이다.
- 모노 멀티사인을 코드로 생성한다. 200 Hz부터 7.9 kHz까지 10개 성분을 동일한 진폭으로 섞고 10 ms 주기로 반복한다. `Spatial Blend = 1`, Spread와 Doppler는 0, 거리 Gain은 1로 고정한다.
- 현재 Spatializer는 기본 5 ms 이동 보간을 사용한다. 4밴드, 개별 거리 감쇠, 공기 흡수와 차폐를 활성화하는 컴포넌트는 추가하지 않는다. Steam Audio의 `Direct Binaural`은 켜고 HRTF 보간은 `Nearest`로 고정한다. 반사·차폐·공기 흡수·directivity·pathing은 끈다. Unity SDK는 직접음 HRTF 예제를 사용한다.
- Player는 실행 시 실제 샘플레이트, 스테레오 모드, DSP 버퍼 크기 및 선택한 플러그인 이름을 검사한다. 장치나 OS가 버퍼나 출력 구성을 바꾸면 해당 조건을 실패로 처리한다.

## 지표와 원자료

| 항목 | 절차 | 결과 |
|---|---|---|
| 각도별 좌우 출력비 | 방위각 −180°부터 150°까지 30° 간격, 고도 −45°·0°·45°의 36개 조건. 매번 250 ms 안정화 후 250 ms를 분석한다. | 좌·우 RMS, `L−R` 레벨차(dB, 양수면 왼쪽이 큼), 오른쪽 전력 비중(%), 전체 스테레오 RMS(dBFS). `angle_summary.csv`와 각도별 WAV. 채널별 RMS의 dB 환산 하한은 −120 dBFS다. |
| 이동 중 출력 | −60°→+60° 단계를 3회 재생하고, 수평 원형 이동을 초당 1회전으로 2초 동안 적용한다. Unity 갱신 프레임의 명령 시각을 함께 저장한다. | 10 ms 구간 사이 최대 전체 레벨 점프(dB)와 오른쪽 전력 비중 변화량(%p), 11 kHz 차단 고역통과 후 피크와 정지 구간 대비 증가량. `motion_summary.csv`, `motion_trace.csv`, 이동별 WAV 및 DSP 블록 시각. 고역 피크는 파형에서 클릭 후보를 찾는 데 쓰인다. |
| 단계 응답 시간 | 명령 후 오른쪽 전력 비중이 최종 정지 구간 중앙값에서 5%p 이내이고 전체 레벨이 0.5 dB 이내인 상태가 10 ms 구간 3개 연속 유지되는 첫 구간의 중앙 시각을 기록한다. | `step_settle_ms`. 성공 구간이 없으면 빈 셀. 프레임 갱신과 DSP 블록 경계의 영향을 받는 Unity 내부 응답 시간이다. |
| DSP CPU | 실제 재생 음원 1·8·16·32개를 정지·원형 이동 상태로 각각 실행한다. 250 ms 준비 후 조건마다 5초 동안 독립 Player에서 기록한다. `isPlaying && !isVirtual`인 소스 수를 매 프레임 확인한다. | Audio Profiler의 `DSP CPU` 프레임별 %, 각 실행 중앙값·p95(nearest rank), 실제 재생 수. `cpu_summary.csv`, `dsp_cpu_frames.csv`, `audio.raw` 및 `voices.csv`. [Unity Audio Profiler](https://docs.unity3d.com/6000.0/Documentation/Manual/ProfilerAudio.html) |

각도·이동에는 Unity 리스너의 스테레오 믹스 버퍼를 사용한다. 테스트 리스너는 믹스를 캡처한 뒤 장치로 전달되는 버퍼를 항상 0으로 지워 스피커와 헤드폰을 무음으로 유지한다. 정적 패닝의 dB 차이는 렌더러의 출력 특성으로 해석한다. DSP CPU에는 Unity 믹싱, 이펙트 처리와 모든 비교군에 공통인 리스너 무음 처리의 비용이 포함된다. 렌더러별 값은 동일한 버퍼와 실제 음원 수에서 비교한다.

## 결과 보관 및 재분석

`Results/<UTC 실행 ID>/`에 요약 CSV, 입력 파일 해시, 실제 오디오 설정, 빌드·Player 로그를 저장한다. 원자료는 `<버퍼>/<렌더러>/signal` 및 `<버퍼>/<렌더러>/cpu`에 있다. Unity가 원본 프로파일을 읽지 못했으면 `profiler_export.log`를 확인한다. 성공한 실행은 WAV와 프레임별 수치에서 요약을 다시 계산할 수 있다.

```powershell
python .\Spatializer\Tests\SpatializerComparison\analyze_comparison.py <Results의 실행 폴더>
```

## 공통 기능별 비교

`--mode features`는 현재 Spatializer와 Steam Audio를 모두 패닝으로 설정해 직접음 기능을 하나씩 켠다. Unity Native SDK 원본 예제는 HRTF를 항상 적용하고 아래 기능을 독립해서 켤 수 있는 동등한 설정이 없으므로, 기존 HRTF 비교의 기준으로 사용한다. [Steam Audio Source 문서](https://valvesoftware.github.io/steam-audio/doc/unity/source.html) · [Unity SDK 원본 DSP 코드](https://github.com/Unity-Technologies/NativeAudioPlugins/blob/bc7893edbba4c8a592777e590e34f21a11d762b4/NativeCode/Plugin_Spatializer.cpp#L209-L247)

| 조건 | 공통 입력과 검증 | 모델 차이 |
|---|---|---|
| 패닝 | HRTF를 끄고 거리 Gain을 1로 고정한다. 수평 −60°/+60°에서 좌우 방향을 확인한다. | 각 렌더러의 기본 패닝을 사용한다. |
| 패닝 + 거리 감쇠 | 1 m 기준 역거리 모델을 켠다. 8→32 m의 레벨차를 −12.04 dB와 비교한다. | 현재는 자유음장 거리 모드, Steam Audio는 `Physics Based`를 사용한다. |
| 패닝 + 공기 흡수 | 거리 Gain은 1이며, 8→32 m에서 200 Hz와 7.9 kHz의 감소량을 확인한다. | 현재는 표준 대기 조건의 ISO 9613-1 모델 및 하이셸프, Steam Audio는 `Simulation Defined`의 기본 모델 및 3밴드 EQ를 사용한다. |
| 패닝 + 차폐 | 한쪽 반공간을 가상으로 차폐하고 동일한 열림/가림 상태를 보낸다. 저역 차폐 게인을 약 −12 dB에 맞춘다. | 현재는 1.2 kHz 저역통과와 30 ms 전환을 사용한다. Steam Audio는 `User Defined` 스칼라 차폐를 사용한다. 충돌체 탐색·벽 투과 비용은 계측 범위 밖이다. |

정지는 20 m에서, 이동은 8–32 m의 동일한 반경 변화와 회전 경로에서 측정한다. 패닝을 포함해 각 렌더러의 모든 조건에 같은 경로를 적용한다. 단일 음원의 WAV로 기능이 작동하는지 먼저 확인하고, CPU 조건마다 요청한 모든 음원이 실제로 재생되는지도 확인한다. `feature_cpu_summary.csv`의 패닝 대비 변화량은 동일 렌더러·음원 수·정지/이동·반복 번호끼리 뺀 뒤 중앙값으로 집계한다.

```powershell
python .\Spatializer\Tests\SpatializerComparison\run_comparison.py `
  --unity 'C:\Unity Versions\6000.0.73f1\Editor\Unity.exe' --mode features --cpu-voices 32 --download
```

Windows 오디오 믹서 스레드의 CPU 시간과 블록당 사이클, 전체 Player 프로세스 CPU 시간, Unity Audio Profiler 원본을 기록한다. 스레드와 프로세스의 CPU 수치는 논리 코어 하나의 사용률로 표시한다. 믹서 스레드 값은 리스너 콜백을 실행한 Windows 스레드의 부하이며 Unity Audio Profiler의 `DSP CPU`와 계측 정의가 다르다. 전체 Player 값에는 메인 스레드의 제어와 프로파일링 등도 포함된다.

기존 `.work/<실행 ID>/`에 동일 Unity 버전의 비교용 Mono Player가 있으면 `--prebuilt`로 해당 실행 폴더를 지정할 수 있다. 이 경우 테스트 Player를 복사해 계측 스크립트만 다시 컴파일하고, Unity Editor를 띄우지 않는다. WAV와 Windows CPU 지표 및 `audio.raw`는 저장되며 Unity `DSP CPU` 열은 해당 원본을 Unity Editor에서 내보낸 뒤에 채울 수 있다. `feature_signal_checks.csv`에 검증 결과, `feature_cpu_runs.csv`에 반복별 결과, `feature_cpu_summary.csv`에 중앙값을 저장한다.

## 복합 기능 비교

`--mode combined`는 두 렌더러에서 거리 감쇠, 공기 흡수, 차폐를 동시에 켠다. 음원 32개를 기본값으로 사용하며 정지·이동 각각을 5초씩 3회 측정한다. 기본 패닝 비용도 같은 실행에서 측정한다. Demo Spatializer에는 4밴드 중립 설정을 함께 켠 조건을 추가한다.

```powershell
python .\Spatializer\Tests\SpatializerComparison\run_comparison.py `
  --unity 'C:\Unity Versions\6000.0.73f1\Editor\Unity.exe' --mode combined
```

복합 조건의 WAV는 같은 방향에서 개방 8 m, 개방 32 m, 가림 8 m를 캡처한다. `second_minus_first_*`는 8→32 m의 변화이며 `blocked_minus_near_*`는 8 m에서 차폐로 생긴 변화다. 공통 기능 비교에는 HRTF를 끈 패닝, 동일한 음원 경로와 차폐 상태를 사용한다. Demo는 차폐 저역통과를, Steam Audio는 스칼라 차폐를 사용한다.
