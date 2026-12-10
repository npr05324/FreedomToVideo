using System.Text;

namespace FreedomToVideo.Services;

public sealed class AcademicReference
{
    public string Category { get; init; } = string.Empty;
    public string FeatureName { get; init; } = string.Empty;
    public string AuthorsYear { get; init; } = string.Empty;
    public string Citation { get; init; } = string.Empty;
    public string AppliedModule { get; init; } = string.Empty;
    public string ReferenceUrl { get; init; } = string.Empty;
}

/// <summary>
/// Academic &amp; technical citations for every forensic, photogrammetric, image restoration,
/// and offline AI algorithm implemented in Freedom to Video (for informational reference).
/// </summary>
public static class AcademicReferences
{
    public const string DisclaimerText =
        "본 프로그램의 모든 분석·복원 결과는 공문서 또는 공식 감정서가 아닌 영상 검토용 참고자료이며, " +
        "최종 사실 확인 및 법적 판단은 반드시 원본 영상 육안 확인을 통해 담당자가 수행해야 합니다.";

    public static IReadOnlyList<AcademicReference> All => new AcademicReference[]
    {
        new()
        {
            Category = LanguageManager.Pick("물리 영상 복원", "Physical image restoration"),
            FeatureName = LanguageManager.Pick("다중 프레임 정합 합성 (위상상관 기반)", "Multi-frame alignment and stacking (phase correlation)"),
            AuthorsYear = "Kuglin & Hines (1975)",
            Citation = "Kuglin, C. D., & Hines, D. C. (1975). The phase correlation image alignment method. In Proceedings of the IEEE International Conference on Cybernetics and Society (ICCS) (pp. 163-165). IEEE.",
            AppliedModule = "MultiFrameRestorationService",
            ReferenceUrl = "https://ieeexplore.ieee.org"
        },
        new()
        {
            Category = LanguageManager.Pick("물리 영상 복원", "Physical image restoration"),
            FeatureName = LanguageManager.Pick("다중 프레임 Shift-and-Add / 중앙값 초해상도", "Multi-frame shift-and-add / median super-resolution"),
            AuthorsYear = "Farsiu et al. (2004)",
            Citation = "Farsiu, S., Robinson, M. D., Elad, M., & Milanfar, P. (2004). Fast and robust multiframe super resolution. IEEE Transactions on Image Processing, 13(10), 1327-1344. https://doi.org/10.1109/TIP.2004.834669",
            AppliedModule = "MultiFrameRestorationService",
            ReferenceUrl = "https://doi.org/10.1109/TIP.2004.834669"
        },
        new()
        {
            Category = LanguageManager.Pick("모션블러 복원", "Motion blur restoration"),
            FeatureName = LanguageManager.Pick("반복 역컨볼루션 (Richardson-Lucy Deconvolution)", "Iterative deconvolution (Richardson-Lucy)"),
            AuthorsYear = "Richardson (1972); Lucy (1974)",
            Citation = "Richardson, W. H. (1972). Bayesian-based iterative method of image restoration. Journal of the Optical Society of America, 62(1), 55-59; Lucy, L. B. (1974). An iterative technique for the rectification of observed distributions. The Astronomical Journal, 79, 745-754.",
            AppliedModule = "MultiFrameRestorationService",
            ReferenceUrl = "https://doi.org/10.1364/JOSA.62.000055"
        },
        new()
        {
            Category = LanguageManager.Pick("모션블러 복원", "Motion blur restoration"),
            FeatureName = LanguageManager.Pick("주파수 영역 Wiener 역필터 복원", "Frequency-domain Wiener inverse filtering"),
            AuthorsYear = "Gonzalez & Woods (2018)",
            Citation = "Gonzalez, R. C., & Woods, R. E. (2018). Digital Image Processing (4th ed., Chapter 5: Image Restoration and Reconstruction). Pearson.",
            AppliedModule = "MultiFrameRestorationService",
            ReferenceUrl = "https://www.pearson.com"
        },
        new()
        {
            Category = LanguageManager.Pick("렌즈 왜곡 보정", "Lens distortion correction"),
            FeatureName = LanguageManager.Pick("광각 블랙박스 방사 렌즈 왜곡 보정 (Brown-Conrady)", "Radial distortion correction for wide-angle dashcams (Brown-Conrady)"),
            AuthorsYear = "Brown (1966); Zhang (2000)",
            Citation = "Brown, D. C. (1966). Decentering distortion of lenses. Photogrammetric Engineering, 32(3), 444-462; Zhang, Z. (2000). A flexible new technique for camera calibration. IEEE Transactions on Pattern Analysis and Machine Intelligence, 22(11), 1330-1334.",
            AppliedModule = "LensUndistortionService",
            ReferenceUrl = "https://doi.org/10.1109/34.888718"
        },
        new()
        {
            Category = LanguageManager.Pick("차량 신호 분석", "Vehicle lamp analysis"),
            FeatureName = LanguageManager.Pick("방향지시등/제동등 점멸 FFT & 광도 시계열 분석", "Turn signal and brake light blinking (FFT and brightness over time)"),
            AuthorsYear = "Cooley & Tukey (1965); Chen & Peng (2012)",
            Citation = "Cooley, J. W., & Tukey, J. W. (1965). An algorithm for the machine calculation of complex Fourier series. Mathematics of Computation, 19(90), 297-301; Chen, H.-T., & Peng, L.-W. (2012). Real-time brake-light detection and nighttime vehicle rear-lamp analysis. IEEE Sensors Journal; 국토교통부 「자동차 및 자동차부품의 성능과 기준에 관한 규칙」 제44조(분당 60~120회 점멸).",
            AppliedModule = "ViolationAssistService",
            ReferenceUrl = "https://www.law.go.kr"
        },
        new()
        {
            Category = LanguageManager.Pick("차선·침범 분석", "Lane and line-crossing analysis"),
            FeatureName = LanguageManager.Pick("Hough 직선 변환 기반 황색 중앙선 검출 및 추적", "Yellow center line detection and tracking (Hough transform)"),
            AuthorsYear = "Duda & Hart (1972)",
            Citation = "Duda, R. O., & Hart, P. E. (1972). Use of the Hough transformation to detect lines and curves in pictures. Communications of the ACM, 15(1), 11-15. https://doi.org/10.1145/361237.361242",
            AppliedModule = "ViolationAssistService",
            ReferenceUrl = "https://doi.org/10.1145/361237.361242"
        },
        new()
        {
            Category = LanguageManager.Pick("원근 속도·거리 계측", "Perspective speed and distance"),
            FeatureName = LanguageManager.Pick("2D DLT 호모그래피 및 역원근 투영(IPM) 속도 계측", "Speed from 2D DLT homography and inverse perspective mapping (IPM)"),
            AuthorsYear = "Hartley & Zisserman (2004); Mallot et al. (1991)",
            Citation = "Hartley, R., & Zisserman, A. (2004). Multiple View Geometry in Computer Vision (2nd ed., Chapter 4: Direct Linear Transformation). Cambridge University Press; Mallot, H. A., Bülthoff, H. H., Little, J. J., & Bohrer, S. (1991). Inverse perspective mapping simplifies optical flow computation and obstacle detection. Biological Cybernetics, 64(3), 177-185.",
            AppliedModule = "HomographyMeasurementService",
            ReferenceUrl = "https://doi.org/10.1007/BF00201978"
        },
        new()
        {
            Category = LanguageManager.Pick("음향 포렌식", "Audio forensics"),
            FeatureName = LanguageManager.Pick("STFT 단시간 스펙트럼 기반 충격·스키드·경적 피크 분석", "Impact, skid and horn peaks from short-time spectra (STFT)"),
            AuthorsYear = "Oppenheim & Schafer (2009)",
            Citation = "Oppenheim, A. V., & Schafer, R. W. (2009). Discrete-Time Signal Processing (3rd ed., Chapter 10: Fourier Analysis of Signals Using the DFT). Prentice Hall.",
            AppliedModule = "AudioForensicsService",
            ReferenceUrl = "https://www.pearson.com"
        },
        new()
        {
            Category = LanguageManager.Pick("영상 무결성 진단", "Video integrity"),
            FeatureName = LanguageManager.Pick("PTS/GOP 패킷 불연속 및 이중 압축·프레임 누락 탐지", "PTS/GOP discontinuities, double compression and dropped frames"),
            AuthorsYear = "Wang & Farid (2006)",
            Citation = "Wang, W., & Farid, H. (2006). Exposing digital forgeries in video by detecting double MPEG compression. In Proceedings of the 8th Workshop on Multimedia and Security (MM&Sec '06) (pp. 37-47). ACM. https://doi.org/10.1145/1161366.1161375",
            AppliedModule = "TemporalForensicsService",
            ReferenceUrl = "https://doi.org/10.1145/1161366.1161375"
        },
        new()
        {
            Category = LanguageManager.Pick("영상 무결성 진단", "Video integrity"),
            FeatureName = LanguageManager.Pick("구조적 유사도(SSIM) 기반 프레임 복제 및 장면 점프 탐지", "Duplicated frames and scene jumps (SSIM)"),
            AuthorsYear = "Wang et al. (2004)",
            Citation = "Wang, Z., Bovik, A. C., Sheikh, H. R., & Simoncelli, E. P. (2004). Image quality assessment: From error visibility to structural similarity. IEEE Transactions on Image Processing, 13(4), 600-612. https://doi.org/10.1109/TIP.2003.819861",
            AppliedModule = "TemporalForensicsService",
            ReferenceUrl = "https://doi.org/10.1109/TIP.2003.819861"
        },
        new()
        {
            Category = LanguageManager.Pick("오프라인 AI 번호판", "Offline AI plates"),
            FeatureName = LanguageManager.Pick("경량 실시간 객체 감지 (YOLOv9-Tiny)", "Lightweight real-time object detection (YOLOv9-Tiny)"),
            AuthorsYear = "Wang, Yeh, & Liao (2024)",
            Citation = "Wang, C.-Y., Yeh, I.-H., & Liao, H.-Y. M. (2024). YOLOv9: Learning what you want to learn using programmable gradient information. In European Conference on Computer Vision (ECCV 2024). arXiv:2402.13616.",
            AppliedModule = "LicensePlateDetectorService / PrivacyRedactionService",
            ReferenceUrl = "https://arxiv.org/abs/2402.13616"
        },
        new()
        {
            Category = LanguageManager.Pick("오프라인 AI 번호판", "Offline AI plates"),
            FeatureName = LanguageManager.Pick("경량 초해상도 화질 보정 (Real-ESRGAN Compact)", "Lightweight super-resolution (Real-ESRGAN Compact)"),
            AuthorsYear = "Wang et al. (2021)",
            Citation = "Wang, X., Xie, L., Dong, C., & Shan, Y. (2021). Real-ESRGAN: Training real-world blind super-resolution with pure synthetic data. In Proceedings of the IEEE/CVF International Conference on Computer Vision Workshops (ICCVW) (pp. 1905-1914).",
            AppliedModule = "PlateEnhancementService",
            ReferenceUrl = "https://arxiv.org/abs/2107.10833"
        },
        new()
        {
            Category = LanguageManager.Pick("오프라인 AI 번호판", "Offline AI plates"),
            FeatureName = LanguageManager.Pick("한국어 문자 인식 (PaddleOCR PP-OCRv5 & CTC)", "Korean text recognition (PaddleOCR PP-OCRv5 and CTC)"),
            AuthorsYear = "Cui et al. (2025); Graves et al. (2006)",
            Citation = "Cui, C., et al. (2025). PaddleOCR 3.0 Technical Report (PP-OCRv5 Multilingual Recognition). arXiv:2507.05595; Graves, A., Fernández, S., Gomez, F., & Schmidhuber, J. (2006). Connectionist temporal classification: Labelling unsegmented sequence data with recurrent neural networks. In ICML '06 (pp. 369-376).",
            AppliedModule = "KoreanPlateOcrService",
            ReferenceUrl = "https://arxiv.org/abs/2507.05595"
        },
        new()
        {
            Category = LanguageManager.Pick("12대 중과실 보조", "12 major offenses"),
            FeatureName = LanguageManager.Pick("횡단보도 보행자·차량 동시 감지 (YOLOX-Nano)", "Pedestrians and vehicles at crosswalks (YOLOX-Nano)"),
            AuthorsYear = "Ge et al. (2021)",
            Citation = "Ge, Z., Liu, S., Wang, F., Li, Z., & Sun, J. (2021). YOLOX: Exceeding YOLO series in 2021. arXiv:2107.08430.",
            AppliedModule = "RoadObjectDetectorService / MajorViolationAssistService",
            ReferenceUrl = "https://arxiv.org/abs/2107.08430"
        },
        new()
        {
            Category = LanguageManager.Pick("12대 중과실 보조", "12 major offenses"),
            FeatureName = LanguageManager.Pick("다중 과제 노면 인식 (차선·정지선·횡단보도, YOLOP 구조 참고)", "Multi-task road marking segmentation (lanes, stop lines, crosswalks, after YOLOP)"),
            AuthorsYear = "Wu et al. (2022)",
            Citation = "Wu, D., Liao, M., Zhang, W., Wang, X., Bai, X., Cheng, W., & Liu, W. (2022). YOLOP: You only look once for panoptic driving perception. Machine Intelligence Research, 19(6), 550-562. https://doi.org/10.1007/s11633-022-1339-y",
            AppliedModule = "RoadSceneDetector / AutoViolationScanService",
            ReferenceUrl = "https://link.springer.com/article/10.1007/s11633-022-1339-y"
        },
        new()
        {
            Category = LanguageManager.Pick("12대 중과실 보조", "12 major offenses"),
            FeatureName = LanguageManager.Pick("다중 차량 추적 및 평가 지표 설계 (ByteTrack / HOTA)", "Multi-vehicle association and tracking evaluation (ByteTrack / HOTA)"),
            AuthorsYear = "Zhang et al. (2022); Luiten et al. (2021)",
            Citation = "Zhang, Y., Sun, P., Jiang, Y., Yu, D., Weng, F., Yuan, Z., Luo, P., Liu, W., & Wang, X. (2022). ByteTrack: Multi-object tracking by associating every detection box. In ECCV 2022; Luiten, J., et al. (2021). HOTA: A higher order metric for evaluating multi-object tracking. IJCV, 129, 548-578.",
            AppliedModule = "AutoViolationScanService",
            ReferenceUrl = "https://www.ecva.net/papers/eccv_2022/papers_ECCV/papers/136820001.pdf"
        },
        new()
        {
            Category = LanguageManager.Pick("12대 중과실 보조", "12 major offenses"),
            FeatureName = LanguageManager.Pick("도로 이상 장애물·낙하물 단서 평가 (Fishyscapes 기준)", "Road obstacle and anomaly evaluation (after Fishyscapes)"),
            AuthorsYear = "Blum et al. (2021)",
            Citation = "Blum, H., Sarlin, P.-E., Nieto, J., Siegwart, R., & Cadena, C. (2021). The Fishyscapes benchmark: Measuring blind spots in semantic segmentation. International Journal of Computer Vision, 129(11), 3119-3135. https://doi.org/10.1007/s11263-021-01511-6",
            AppliedModule = "RoadDebrisDetector / AutoViolationScanService",
            ReferenceUrl = "https://link.springer.com/article/10.1007/s11263-021-01511-6"
        },
        new()
        {
            Category = LanguageManager.Pick("원근 속도·거리 계측", "Perspective speed and distance"),
            FeatureName = LanguageManager.Pick("노면 좌표 보정 기반 영상 속도 추정 및 오차 검증 (BrnoCompSpeed)", "Calibrated road-plane speed estimation and ground-truth error bounds (BrnoCompSpeed)"),
            AuthorsYear = "Sochor et al. (2018)",
            Citation = "Sochor, J., Juránek, R., Špaňhel, J., Maršík, L., Široký, A., & Herout, A. (2018). Comprehensive data set for automatic single camera visual speed measurement (BrnoCompSpeed). IEEE Transactions on Intelligent Transportation Systems, 20(5), 1633-1643. arXiv:1702.06441.",
            AppliedModule = "HomographyMeasurementService / LaneSpeedEstimator",
            ReferenceUrl = "https://arxiv.org/abs/1702.06441"
        },
        new()
        {
            Category = LanguageManager.Pick("12대 중과실 보조", "12 major offenses"),
            FeatureName = LanguageManager.Pick("템플릿 추적·화물 낙하·개문·사행 주행 변위 분석", "Template tracking for falling cargo, open doors and weaving"),
            AuthorsYear = "Lucas & Kanade (1981); 법령 기준",
            Citation = "Lucas, B. D., & Kanade, T. (1981). An iterative image registration technique with an application to stereo vision. In IJCAI (pp. 674-679); 대한민국 「교통사고처리 특례법」 제3조 제2항 단서(12대 중과실 유형: 신호위반, 중앙선 침범, 제한속도 +20km/h 초과, 횡단보도 보행자 보호, 어린이보호구역 등).",
            AppliedModule = "MajorViolationAssistService / HomographyMeasurementService",
            ReferenceUrl = "https://www.law.go.kr"
        },
        new()
        {
            Category = LanguageManager.Pick("UI/UX 인간공학", "UI/UX ergonomics"),
            FeatureName = LanguageManager.Pick("사용성 10원칙(시스템 상태 가시성·진행 취소·쉬운 용어)", "10 usability heuristics (visible status, cancel, plain language)"),
            AuthorsYear = "Nielsen (1994)",
            Citation = "Nielsen, J. (1994). Enhancing the explanatory power of usability heuristics. In Proceedings of the SIGCHI Conference on Human Factors in Computing Systems (pp. 152-158). ACM.",
            AppliedModule = "ForensicWorkbenchWindow / PlateInspectorWindow",
            ReferenceUrl = "https://doi.org/10.1145/191666.191729"
        },
        new()
        {
            Category = LanguageManager.Pick("UI/UX 인간공학", "UI/UX ergonomics"),
            FeatureName = LanguageManager.Pick("인지 부하 이론 기반 단계적 안내(3단계 카드·순서 힌트)", "Step-by-step guidance based on cognitive load theory"),
            AuthorsYear = "Sweller (1988)",
            Citation = "Sweller, J. (1988). Cognitive load during problem solving: Effects on learning. Cognitive Science, 12(2), 257-285.",
            AppliedModule = "ForensicWorkbenchWindow / PlateInspectorWindow / BeginnerGuideWindow",
            ReferenceUrl = "https://doi.org/10.1207/s15516709cog1202_4"
        },
        new()
        {
            Category = LanguageManager.Pick("UI/UX 인간공학", "UI/UX ergonomics"),
            FeatureName = LanguageManager.Pick("피츠의 법칙 기반 주요 조작 타깃 배치·크기 최적화", "Target size and placement based on Fitts's law"),
            AuthorsYear = "Fitts (1954)",
            Citation = "Fitts, P. M. (1954). The information capacity of the human motor system in controlling the amplitude of movement. Journal of Experimental Psychology, 47(6), 381-391.",
            AppliedModule = "ForensicWorkbenchWindow / PlateInspectorWindow",
            ReferenceUrl = "https://doi.org/10.1037/h0055392"
        },
        new()
        {
            Category = LanguageManager.Pick("UI/UX 인간공학", "UI/UX ergonomics"),
            FeatureName = LanguageManager.Pick("힉-하이만 법칙 기반 4대 주요 위반 원클릭 빠른 선택 칩", "Four one-click quick picks based on the Hick-Hyman law"),
            AuthorsYear = "Hick (1952); Hyman (1953)",
            Citation = "Hick, W. E. (1952). On the rate of gain of information. Quarterly Journal of Experimental Psychology, 4(1), 11-26; Hyman, R. (1953). Stimulus information as a determinant of reaction time. Journal of Experimental Psychology, 45(3), 188-196.",
            AppliedModule = "ForensicWorkbenchWindow",
            ReferenceUrl = "https://doi.org/10.1080/17470215208416600"
        },
        new()
        {
            Category = LanguageManager.Pick("UI/UX 인간공학", "UI/UX ergonomics"),
            FeatureName = LanguageManager.Pick("공공 디지털 UI 표준(KRDS) 및 색상·텍스트 이중 상태 피드백(WCAG 2.1)", "Korean government design system (KRDS) and color-plus-text status (WCAG 2.1)"),
            AuthorsYear = "행정안전부 (2024); W3C (2018)",
            Citation = "행정안전부 (2024). 대한민국 정부 디지털 서비스 UI/UX 디자인 시스템(KRDS); W3C (2018). Web Content Accessibility Guidelines (WCAG) 2.1.",
            AppliedModule = "Themes/KrdsTheme.xaml / ForensicWorkbenchWindow / PlateInspectorWindow",
            ReferenceUrl = "https://www.krds.go.kr"
        },
        new()
        {
            Category = LanguageManager.Pick("경량 AI · 개인정보 비식별", "Lightweight AI · privacy masking"),
            FeatureName = LanguageManager.Pick("초경량 실시간 얼굴 탐지 (YuNet ONNX)", "Tiny real-time face detection (YuNet ONNX)"),
            AuthorsYear = "Wu et al. (2023)",
            Citation = "Wu, W., Peng, H., & Yu, S. (2023). YuNet: A tiny millisecond-level face detector. Machine Intelligence Research, 20(5), 656-665.",
            AppliedModule = "FaceDetectorService / PrivacyRedactionService",
            ReferenceUrl = "https://doi.org/10.1007/s11633-023-1423-y"
        },
        new()
        {
            Category = LanguageManager.Pick("경량 AI · 개인정보 비식별", "Lightweight AI · privacy masking"),
            FeatureName = LanguageManager.Pick("비가역 비식별화 (엔트로피 소거·암호학적 난수 마스킹·동적 추적)", "Irreversible masking (detail removal, cryptographic random masks, tracking)"),
            AuthorsYear = "Newton et al. (2005)",
            Citation = "Newton, E. M., Sweeney, L., & Malin, B. (2005). Preserving privacy by de-identifying face images. IEEE Transactions on Knowledge and Data Engineering, 17(2), 232-243.",
            AppliedModule = "PrivacyRedactionService / RedactionExportWindow",
            ReferenceUrl = "https://doi.org/10.1109/TKDE.2005.32"
        },
        new()
        {
            Category = LanguageManager.Pick("AI 편집·합성 판별", "AI editing and synthesis checks"),
            FeatureName = LanguageManager.Pick("디지털 콘텐츠 출처·이력 인증 표준 (C2PA / JUMBF)", "Content provenance standard (C2PA / JUMBF)"),
            AuthorsYear = "C2PA (2024)",
            Citation = "Coalition for Content Provenance and Authenticity (2024). C2PA Technical Specification v2.1 (JUMBF / ISO BMFF Content Credentials).",
            AppliedModule = "AiManipulationDetectorService",
            ReferenceUrl = "https://c2pa.org/specifications/specifications/2.1/specs/C2PA_Specification.html"
        },
        new()
        {
            Category = LanguageManager.Pick("AI 편집·합성 판별", "AI editing and synthesis checks"),
            FeatureName = LanguageManager.Pick("생성형 신경망 업샘플링 주파수 스펙트럼 결함 분석", "Spectral artifacts from generative upsampling"),
            AuthorsYear = "Durall et al. (2020)",
            Citation = "Durall, R., Keuper, M., & Keuper, J. (2020). Watch your up-convolution: CNN based generative deep neural networks are failing to reproduce spectral distributions. In IEEE/CVF CVPR (pp. 7890-7899).",
            AppliedModule = "AiManipulationDetectorService",
            ReferenceUrl = "https://doi.org/10.1109/CVPR42600.2020.00791"
        },
        new()
        {
            Category = LanguageManager.Pick("AI 편집·합성 판별", "AI editing and synthesis checks"),
            FeatureName = LanguageManager.Pick("SRM 공간 잡음 잔차 및 국소 합성 영역 위변조 탐지", "Local tampering from SRM noise residuals"),
            AuthorsYear = "Fridrich & Kodovsky (2012); Cozzolino & Verdoliva (2020)",
            Citation = "Fridrich, J., & Kodovsky, J. (2012). Rich models for steganalysis of digital images. IEEE TIFS, 7(3), 868-882; Cozzolino, D., & Verdoliva, L. (2020). Noiseprint: A CNN-based camera model fingerprint. IEEE TIFS, 15, 144-159.",
            AppliedModule = "AiManipulationDetectorService",
            ReferenceUrl = "https://doi.org/10.1109/TIFS.2019.2916364"
        }
    };

    public static string FormatAllCitations()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[영상에 자유를 - 적용 영상학·포렌식 알고리즘 학술 참고문헌]");
        sb.AppendLine(DisclaimerText);
        sb.AppendLine();
        for (int i = 0; i < All.Count; i++)
        {
            AcademicReference r = All[i];
            sb.AppendLine($"[{i + 1}] ({r.Category} · {r.FeatureName})");
            sb.AppendLine($"    {r.Citation}");
        }
        return sb.ToString();
    }
}
