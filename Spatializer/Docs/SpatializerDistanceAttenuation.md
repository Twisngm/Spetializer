# 자유음장 거리 감쇠

자유음장에서 점음원의 직접음은 구면으로 퍼진다. 음향 세기 `I`는 거리 `r`의 제곱에 반비례하고, 음압 진폭 `p`는 세기의 제곱근에 비례하므로 `1/r`로 줄어든다. 오디오 진폭에 곱할 Gain은 음압 비율이며, 거리 두 배마다 음압 레벨 차이는 `20 log10(1/2) ≈ −6.02 dB`다. [OSHA Technical Manual, Section III, Chapter 5, Appendix B.6](https://www.osha.gov/otm/section-3-health-hazards/chapter-5)

ISO 9613-2는 옥외 전파를 예측할 때 기하학적 확산, 대기 흡수, 지면 효과, 표면 반사, 차폐를 각각 다룬다. 이 모드는 직접음의 기하학적 확산을 모델링한다. 아래 dB 값의 기준은 1m에서의 소스 레벨이다. [ISO 9613-2:2024](https://www.iso.org/standard/74047.html)

## 적용 곡선

Unity 1유닛을 1m로 해석한다. 유효한 3차원 거리 `d`에 대해 거리 Gain은 `1m / max(1m, d)`다. 1m 이내에서 Gain을 1로 제한해 소스와 리스너가 겹쳐도 진폭이 증폭되지 않게 한다. 이 제한은 1m에서 레벨을 정규화하기 위한 구현 선택이다. 거리가 1m를 넘으면 역거리에 따라 연속적으로 줄어든다.

| 거리 | 진폭 Gain | 1m 대비 |
| ---: | ---: | ---: |
| 0–1m | 1 | 0 dB |
| 2m | 0.5 | −6.02 dB |
| 4m | 0.25 | −12.04 dB |
| 8m | 0.125 | −18.06 dB |
| 16m | 0.0625 | −24.08 dB |

## 신호 처리 순서

Unity 2017.1 이후의 오디오 플러그인 API에서 처리 순서는 4밴드 처리(새추레이션 포함) → Panning → 2D/3D 혼합 → 출력 Gain → 거리 Gain이다. 마지막 단계에서 동일한 거리 Gain을 좌우 출력에 곱해 거리별 진폭 비율을 유지한다. 스테레오 이펙트를 우회하는 채널 구성에서도 입력을 출력 채널에 대응시킨 뒤 거리 Gain을 적용한다. 거리 Gain은 기존 `Motion Smoothing Ms` 설정에 따라 보간한다.

Spatial Blend가 1이면 거리 Gain을 그대로 적용한다. 중간 Blend에서는 `(1 − blend) + blend × 거리 Gain`을 사용하고, Blend가 0이면 거리 Gain은 1이다. Unity의 거리 감쇠 콜백은 음원 가청도와 voice 우선순위 계산에 필요한 값을 전달한다. Unity 2017.1 이전 API에서는 호스트가 콜백으로 받은 거리 Gain을 적용한다. [Unity Audio Spatializer SDK](https://docs.unity3d.com/6000.0/Documentation/Manual/AudioSpatializerSDK.html)

## Unity에서 사용

1. Audio Project Settings에서 Spatializer Plugin을 `Demo Spatializer`로 설정한다.
2. AudioSource에서 **Spatialize**를 켜고 **Spatializer Source**를 추가한다. **Propagation → Distance Attenuation**에서 **Free Field**를 선택한다. `SampleScene`의 `TestSource`에는 설정이 적용되어 있다.
3. 같은 방향에서 리스너와 소스 사이를 1m, 2m, 4m로 바꿔 비교한다. 완전한 3D 음원의 감쇠를 비교하려면 Spatial Blend를 1로 둔다.

**Free Field**는 네이티브 파라미터 21을 활성화한다. 플러그인은 소스와 리스너 사이의 3차원 거리로 Gain을 계산한다. 기준 거리는 1m로 고정되며 AudioSource의 Max Distance를 지나도 `1/r`로 계속 줄어든다. **Unity Rolloff**는 Unity가 전달한 AudioSource Rolloff와 기존 감쇠 파라미터로 계산한 Gain을 사용한다. **Output Gain**은 소스 레벨을 조정한다.

### 기존 씬과 프리팹 이관

1. 편집 모드에서 기존 `SpatializerGain`, `SpatializerBands`, `SpatializerDistanceAttenuation` 중 하나 이상이 붙은 게임 오브젝트를 선택한다. 프리팹은 Prefab Mode에서 해당 게임 오브젝트를 선택한다.
2. **Tools → Spatializer → Migrate Selected Sources**를 실행한다. 기존 컴포넌트의 설정을 `Spatializer Source`로 옮긴 뒤 기존 컴포넌트를 제거한다. 여러 오브젝트를 선택할 수 있으며 전체 이관은 한 번의 Undo로 되돌릴 수 있다.
3. Inspector의 **Output**, **4-Band**, **Propagation**, **Advanced**에서 이관된 값을 확인하고 씬 또는 프리팹을 저장한다.

기존 Gain 컴포넌트가 없거나 꺼져 있으면 이관 시 네이티브 기본 Gain인 2를 사용한다. 꺼진 4-band 또는 거리 감쇠 컴포넌트는 해당 기능이 꺼진 상태로 이관된다. 이미 `Spatializer Source`가 있으면 함께 붙어 있는 기존 컴포넌트의 설정 그룹을 가져온다.

## 공기 흡수

스테레오 프로젝트에서 `Spatializer Source`의 **Propagation**에서 **Air Absorption**을 켜고 **Air Pressure (%)**를 조정한다. 공기 흡수는 거리 감쇠 방식과 독립적으로 켤 수 있다. 기본값인 **100%**는 표준 대기압 **101.325kPa**에 해당한다. 입력 범위는 약 19.74–118.43%이며, 씬 저장과 네이티브 DSP에는 기존의 현지 절대 기압 20–120kPa를 사용한다. 기본 상태에서는 공기 흡수가 꺼져 있다. 네이티브 파라미터 23은 활성화, 24는 기압, 25는 온도, 26은 상대습도다.

공기 흡수 계수 `α(f)`는 ISO 9613-1 식으로 주파수와 대기 조건에서 dB/m 단위로 계산한다. 1m 기준 레벨에 맞춰 `L = max(0, 거리 − 1m)`로 두면 공기 흡수 손실은 `α(f) × L`dB, 진폭 Gain은 `10^(−α(f) × L / 20)`이다. 기압은 고전적 흡수항과 산소·질소 이완항에 함께 반영한다. [ISO 9613-1](https://www.iso.org/standard/17426.html) · [ECMA-108 Annex A 공개 계산식](https://www.ecma-international.org/wp-content/uploads/ECMA-108_5th_edition_december_2010.pdf#page=21)

실시간 필터는 500Hz, 1·2·4·8·12·20kHz의 손실에서 최대 7개의 하이셸프를 구성해 목표 진폭 응답을 근사한다. 샘플레이트가 낮으면 마지막 계산 주파수를 샘플레이트의 45%로 제한하고, 매우 긴 경로에서는 기준점의 손실을 최대 100dB로 제한한다. 필터는 4밴드 처리 후 모노로 합친 3D 성분에 적용되고, 이후 패닝과 2D/3D 혼합을 거친다. 거리와 대기 조건의 변화에는 `Motion Smoothing Ms`를 사용한다. Unity의 가청도 콜백에는 기존의 광대역 거리 Gain을 전달한다. [하이셸프 계수식](https://www.w3.org/TR/audio-eq-cookbook/#highshelf)

### 대기 설정 관리

- Unity 에디터의 편집 모드에서 `Override Temperature / Humidity`를 켜고 온도(−20~50°C)와 상대습도(0~100%)를 설정한다. 토글이 꺼져 있으면 **20°C, 상대습도 50%**를 사용한다. 기존 씬과 프리팹에서는 토글이 기본으로 꺼져 있다.
- 플레이 모드에서는 오버라이드 설정이 잠긴다. 씬이나 프리팹에 저장한 값은 플레이 모드와 빌드에서 `Air Absorption`을 켠 음원마다 적용된다. 3D 직접음과 표면 레벨 맵은 같은 대기 조건을 사용한다.
- 민감도는 1m 기준에서 거리·주파수별 dB 응답을 비교한다. 특히 상대습도 30%와 50%에서 1·4·8kHz를 비교하면 저역과 고역의 차이를 확인할 수 있다. 파형의 도달 시간과 위상을 물리적으로 모델링하는 작업은 전파 지연·분산 모델을 도입할 때 다룬다. [Rindel의 대역별 흡수 및 습도 비교](https://www.mdpi.com/2076-3417/14/22/10139)

## 탑뷰 미니맵과 발사음 방향 표시

`SampleScene`의 우측 하단 미니맵은 플레이어를 중심으로 30×30유닛을 표시한다. 지도 위쪽은 월드 +Z이며 중앙 화살표는 플레이어가 바라보는 방향이다. `Tab`은 미니맵을 숨기거나 다시 표시한다. `Space`는 레벨 지도를 확인하는 반복 시험 음원을 켜거나 끈다. 수음 기준은 1인칭 카메라의 AudioListener다.

`Spatial Level Map`은 카메라 시야의 `View Probe Depth`(샘플 씬은 16유닛)까지 15×9×11 격자를 측정한다. 미니맵은 지형과 오브젝트를 흑백으로 표시하고, 보이는 불투명 표면에 음향 레벨에 따른 색을 덧입힌다. 높은 레벨은 주황색, 낮은 레벨은 청록색과 파란색으로 나타난다. `SampleScene`과 `OfficeCQB`에서는 Enemy의 Mumble과 격발음도 재생 중에 미니맵에 표시된다. 표시 하한은 −48 dBFS다.

최신 스테레오 DSP 블록의 4밴드 처리와 샘플별 출력 Gain, Spatial Blend를 가져온다. 각 수음점에 동일한 패닝과 역거리 Gain을 적용해 좌우 출력 샘플의 평균 제곱을 측정한다. 벽에 가려진 수음점에는 기존 투과 필터를 적용한다. 측정한 파워를 `10 log10(파워)`로 변환해 네이티브 Spatializer 출력 기준 dBFS를 구한다.

공기 흡수가 켜져 있으면 블록의 기압으로 구성한 동일한 필터를 지도에도 사용한다. 1m 간격으로 필터링한 모노 신호를 재사용하고, 그 사이의 수음점은 이웃 신호를 선형 보간한다. 필터 상태는 측정 블록 직전의 최대 512샘플로 준비한다. 지도는 각 수음점의 고정 거리와 해당 블록의 기압을 사용하므로 이동 중 리스너 필터의 보간 이력과는 차이가 날 수 있다.

측정값은 초당 최대 20회 갱신하며, 화면에 표시하는 레벨은 매 프레임 완만하게 변한다. `Level Attack Seconds`(기본 0.18초)는 상승, `Level Release Seconds`(기본 0.45초)는 하강의 반응 속도를 정한다. 값이 클수록 순간 피크나 짧은 음량 저하에 덜 민감하다. 각 값을 0으로 설정하면 해당 방향의 변화가 즉시 반영된다.

다른 음원에 연결할 때는 스테레오 프로젝트에서 `Spatialize`를 켜고 `Spatializer Source`에서 **Free Field**를 선택한다. `Spatial Level Map`에 `Spatializer/Acoustic Surface` 셰이더를 지정한다. 표시용 카메라를 비워 두면 활성 미니맵 카메라를 사용한다. 카메라 측정 깊이, 표면 색상 불투명도와 dBFS 범위는 Inspector에서 조정할 수 있다. Built-in Render Pipeline의 카메라 깊이 텍스처와 네이티브 DLL의 수음점 API를 사용한다.

`G`를 누르면 `Demo Gunshot Source`에서 발사음을 한 번 재생한다. 주 화면 중앙 주변에 발사 위치의 상대 방위가 1.25초 동안 표시된다. 회전하거나 이동하면 표시 방향도 그에 맞춰 바뀐다. 다른 발사 음원은 AudioSource에 `Gunshot Emitter`를 추가하고 발사 시 `PlayGunshot()`을 호출하면 된다. 로컬 플레이어의 하위 음원과 로컬 플레이어를 소유자로 지정한 음원은 HUD에서 제외한다.
