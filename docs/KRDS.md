# KRDS 적용 설계서

이 문서는 **영상에 자유를**이 대한민국 범정부 디자인 시스템 **KRDS(Korea Design System)** 를
어떻게 적용했는지 정리한 구현 기준서입니다.

- KRDS 공식 사이트: <https://www.krds.go.kr/>
- 적용 스타일: **표준형(Standard Style Guide)** 의 색상·타이포그래피·형태·레이아웃·엘리베이션 규칙
- 적용 범위: WPF 데스크톱 앱의 헤더, 메뉴, 툴바, 버튼, 입력, 카드, 메타데이터 패널, 모달, 토스트, 상태 표시줄

> KRDS는 웹 표준을 전제로 하지만, 본 앱은 WPF 데스크톱 애플리케이션이므로
> **KRDS의 디자인 토큰과 접근성 원칙을 WPF 리소스/스타일로 매핑**했습니다.
> 공식 인증이나 웹 컴포넌트를 그대로 사용하는 것은 아닙니다.

## 1. 색상 토큰

KRDS 색상 시스템의 시맨틱 계층을 그대로 사용합니다. 실제 정의는
[`src/FreedomToVideo.App/Themes/KrdsTheme.xaml`](../src/FreedomToVideo.App/Themes/KrdsTheme.xaml)에 있습니다.

| 역할 | KRDS 토큰 | 값 | 사용처 |
|---|---|---|---|
| Primary | `primary-50` | `#256EF4` | 주 버튼, 선택 상태, 슬라이더, FAB |
| Primary hover | `primary-60` | `#0B50D0` | 주 버튼 hover, 강조 텍스트 |
| Primary pressed | `primary-70` | `#083891` | 주 버튼 pressed |
| Primary subtle | `primary-5` | `#ECF2FE` | 선택 배경, 정보 배너 |
| Canvas | `gray-0` | `#FFFFFF` | 페이지/카드 배경 |
| Surface | `gray-5` | `#F4F5F6` | 툴바, 상태바, 보조 패널 |
| Hairline | `gray-10` | `#E6E8EA` | 구분선 |
| Border | `gray-20` | `#CDD1D5` | 카드/입력 테두리 |
| Text | `gray-90` | `#1E2124` | 제목/본문 |
| Body | `gray-70` | `#464C53` | 보조 본문 |
| Muted | `gray-70` | `#6D7882` | 메타데이터 라벨 |
| Danger | `danger` | `#DE3412` | 오류/삭제 |
| Warning | `warning` | `#FFB114` | 경고 |
| Success | `success` | `#228738` | 정상 상태 |
| Information | `information` | `#0B78CB` | 안내 |

기존 화면의 `Police*Brush` 키는 호환성을 위해 유지하지만, 값은 모두 위 KRDS 토큰을
가리킵니다. 새 화면은 `Krds*Brush` 키를 사용하는 것을 권장합니다.

## 2. 타이포그래피

- 공식 서체: **Pretendard GOV** (Regular / Medium / SemiBold / Bold)
- 오프라인 포함: `Assets/Fonts/*.otf`를 WPF Resource로 임베드하여 네트워크 없이 동작
- 기본 크기:
  - 앱 타이틀: 19~24px Bold
  - 섹션 제목: 17px Bold
  - 본문/버튼: 15px
  - 보조 라벨: 13px
  - 상태/메타: 11~12px
- 줄 간격은 WPF `TextBlock` 기본 line-height를 사용하되, 카드/폼에서는 1.5배 이상 확보

## 3. 형태와 엘리베이션

| 요소 | Radius | Elevation |
|---|---|---|
| 버튼/입력/칩 | 6px | 없음 |
| 카드/패널 | 8px | 없음 (1px border) |
| 모달/토스트 | 8~10px | `PoliceShadowEffect` (18px blur) |
| FAB | 원형 56px | 약한 그림자 |
| Switch | 12px (40×24) | 없음 |

KRDS의 "경계선으로 엘리베이션 표현" 원칙에 따라 카드/툴바는 그림자 대신
1px `gray-20` 보더를 기본으로 사용합니다.

## 4. 컴포넌트 매핑

| KRDS 컴포넌트 | WPF 구현 | 파일 |
|---|---|---|
| Header / GNB | 흰색 앱바 + 하단 보더, Pretendard GOV | `Views/MainWindow.xaml` |
| Menu | 흰색 메뉴 바, 검정 텍스트, 흰색 드롭다운 | `Views/MainWindow.xaml` |
| Button (Primary) | `PoliceAccentButtonStyle` | `Themes/KrdsTheme.xaml` |
| Button (Secondary) | `PoliceSecondaryButtonStyle` (outline primary) | `Themes/KrdsTheme.xaml` |
| Button (Tertiary) | `PoliceToolButtonStyle` (white outline) | `Themes/KrdsTheme.xaml` |
| Chip / Tag | `PoliceChipButtonStyle` | `Themes/KrdsTheme.xaml` |
| Switch | `PoliceEngineToggleStyle` | `Themes/KrdsTheme.xaml` |
| Card | `PoliceCardStyle` | `Themes/KrdsTheme.xaml` |
| Toast | 하단 중앙, 흰 카드 + 시맨틱 아이콘 | `Views/ToastWindow.xaml` |
| Modal | `AboutWindow`, `MetadataWindow`, `PreprocessWindow` | `Views/*` |
| Timeline | Slider + A/B band + I-frame tick overlay | `Views/MainWindow.xaml(.cs)` |

## 5. 접근성 (WCAG 2.1 AA 지향)

- **색상 대비**: Primary `#256EF4` 위 흰색, `#1E2124` 본문/흰 배경, `#464C53` 보조 텍스트 조합 사용
- **포커스**: 모든 버튼 스타일에 `IsKeyboardFocused` 시 2px primary 보더
- **조작 영역**: 툴바 버튼 최소 40px, 주요 버튼 44px, FAB 56px
- **색상 외 정보**: A/B 마커에 문자 라벨, 활성 채널에 `선택` 배지, 키프레임은 눈금으로 표시
- **키보드**: 모든 주요 기능에 단축키 제공 (`README.md` 단축키 표)
- **모션 최소화**: 과도한 애니메이션 없이 슬라이더/토스트만 최소 전환
- **텍스트 확대**: WPF DPI 배율 및 125~200% 배율에서 레이아웃 유지

## 6. 레이아웃

- 상단: 앱바(64~88px) → 메뉴(34~40px) → 툴바(56px)
- 본문: 영상 영역(black canvas) + 메타데이터 드로어(410px, 선택형)
- 하단: 타임라인/전송 컨트롤 + 상태바
- 간격: 4/8/12/16/24px 스케일
- FHD/QHD/UHD 및 고DPI에서 `UniformGrid`로 채널 타일 자동 배치

## 7. KRDS와 다른 점 / 제한

- KRDS는 웹 컴포넌트/HTML 기준이므로, WPF 네이티브 컨트롤의 키보드·스크린리더 동작은
  Windows 플랫폼 관례를 따릅니다.
- 정부 상징(태극기/정부 로고)은 앱 성격상 교통 영상 분석 도구 아이콘으로 대체했습니다.
  실제 기관 배포 시에는 KRDS 표준형 로고·기관명 표기 규칙을 별도 적용해야 합니다.
- KRDS의 "선명하게(어두운 배경)"에 대응하는 **다크 모드**를 구현했습니다.
  `KrdsDarkColors.xaml`을 런타임에 병합/해제하며, `Ctrl+D` 또는 앱바 🌙/☀ 버튼으로
  전환합니다. Windows 타이틀바도 DWM API로 함께 전환됩니다.
- 다크 모드는 KRDS의 고대비/선명한 화면 원칙을 참고한 색상이며, KRDS 웹의
  공식 다크 테마를 그대로 복제한 것은 아닙니다.
- KRDS 웹 컴포넌트의 ripple/모션을 그대로 재현하지 않고, 데스크톱에 적합한
  최소 전환만 사용했습니다.

## 8. 참고

- [KRDS 디자인 스타일 소개](https://krds.go.kr/html/site/style/style_01.html)
- [KRDS 색상](https://www.krds.go.kr/html/site/style/style_02.html)
- [KRDS 타이포그래피](https://www.krds.go.kr/html/site/style/style_03.html)
- [KRDS 버튼](https://www.krds.go.kr/html/site/component/component_05_02.html)
- [KRDS 피드백/모달](https://www.krds.go.kr/html/site/component/component_04_05.html)
- [Pretendard GOV](https://github.com/orioncactus/pretendard/tree/main/packages/pretendard-gov)
