# DLWC Duo

**DLWC Duo** (Digital Laser & Wavemeter Controller) — TOPTICA DLC pro 레이저 컨트롤러와 HighFinesse WS/6 파장계를 함께 제어하는 C# / Avalonia 프로그램 (.NET 10).

- 이름: DLC(Digital Laser Controller)에 Wavemeter를 더한 **DLWC**, 두 장비(레이저 컨트롤러 + 파장계)와 두 레이저(Laser 1·2)를 함께 다룬다는 뜻의 **Duo**. 이전 이름은 DLC_PRO입니다.
- 솔루션 `DLWC Duo.slnx` · 프로젝트 `DLWC Duo.csproj` · 실행 파일 `DLWC Duo.exe` · 설정 폴더 `%AppData%\DLWC Duo`
- 이전 이름의 설정 폴더(`%AppData%\DLC_PRO`)가 있으면 처음 실행할 때 설정 파일(*.ini)을 자동으로 복사합니다(원본 유지).
- C# 네임스페이스에는 공백을 쓸 수 없어 코드에서는 `DLWC_Duo`를 씁니다.
- 사용자 매뉴얼: [DLWC Duo 사용자매뉴얼.docx](<Docs/DLWC Duo 사용자매뉴얼.docx>)

## 실행

```powershell
dotnet run --project "DLWC Duo.csproj"
```

시작 화면은 하드웨어 상태 대시보드입니다. TCP/IP 주소를 입력하거나 **IP 장비 검색**을 이용해 연결합니다. USB는 COM 포트를 선택합니다. 연결 후 감지된 레이저 행을 클릭하면 해당 레이저의 제어 탭이 열립니다. 현재는 한 컨트롤러의 레이저 1·2를 지원합니다.

상단 **AMP OFF / ALL OFF**는 감지된 모든 레이저에 적용됩니다. Laser 페이지 안의 개별 OFF는 선택한 레이저에 적용됩니다. 레이저별 안전 설정과 주파수 변환 설정은 별도 저장하고 통신 설정은 공유합니다.

**장비 보호값은 읽기 전용입니다.** Maximum Current, 공장값, 교정 계수는 변경할 수 없습니다. Console은 단일 조회 명령만 허용하며, Maintenance/Service 권한 상승은 차단됩니다. Settings의 **앱 전류 상한**은 장비 공장값을 바꾸지 않는 소프트웨어 제한입니다. 자세한 범위는 [읽기 전용 보호](Docs/보호값_읽기전용.md)를 참고하세요.

## 튜닝 계수 교정 · 데모 모드

- **튜닝 계수 교정**: Scan & Lock → MHz 축 탭. [스캔 CSV 저장]으로 저장한 스캔(또는 현재 스캔)에서 Cs D2(F'=5–F'=4, F'=5–F'=3) 또는 6P3/2→7S1/2(F''=4–F''=3) 간격으로 피에조 튜닝 계수를 계산합니다.
  - 간격 일치(기본 3 %)와 분산형 우세(0 V 기준 대칭도) 조건을 통과하면 입력란에 넣고 레이저별로 저장합니다.
  - 기본값은 Laser 1 328 MHz/V, Laser 2(1470 nm) 492.7 MHz/V입니다.
- **데모 모드**: 연결 막대의 [데모 연결 (가상 장비)] 또는 `-- --demo`를 쓰면, 하드웨어 없이 레이저 2대짜리 가상 DLC pro로 모든 제어 UI를 볼 수 있습니다. 루프백으로만 동작하며 실제 장비에는 접속하지 않습니다.
- 자세한 내용은 [튜닝 계수 교정·데모 모드](Docs/튜닝계수_교정_데모모드_2026-10-01.md)를 참고하세요.

## Auto Lock (세슘 편광 분광 자동 락)

사이드 메뉴 **Auto Lock**은 온도·PZT·전류를 바꿔 Cs D2 F=4→F'=5를 찾아 락하고, 풀리면 다시 락합니다. **온도·전류·PZT 전압·스윕 폭의 최소·최대값을 모두 입력하고 [적용]하지 않으면 시작되지 않으며**, 장비에 쓰기 직전에도 한계를 다시 확인합니다. PID 설정은 바꾸지 않습니다. **[락 과정 기록 시작]**은 직접 락하는 동안의 변수와 파형을 락이 될 때까지 zip 하나로 저장합니다. 자세한 내용은 [자동 락](Docs/자동락_2026-12-27.md)을 참고하세요.

## 파장계 (HighFinesse WS/6)

사이드 메뉴 **Wavemeter**에서 WLM 주 화면의 설정(Result unit, Range, Pulse, Precision, Exposure, Interval, Autocalibration, Average)을 조작합니다. **Start**를 누르면 측정을 시작하고 **WLM LongTerm graph** 창이 별도 창으로 열립니다. 레이저 제어 창과 나란히 파장이나 주파수 추세를 볼 수 있습니다. 상단 바에도 WLM 현재 값이 표시됩니다.

WLM 프로그램(`Wavelength Meter WS/6 VisIR`)을 같은 PC에서 켜 둔 상태로 사용합니다. 통신은 설치된 `System32\wlmData.dll`로 합니다. 연결 해제나 앱 종료는 WLM 측정 상태를 바꾸지 않습니다. 실제 장비 없이 화면을 확인하려면 `dotnet run --project "DLWC Duo.csproj" -- --wlm-sim`을 실행합니다. 자세한 내용은 [파장계 연동](Docs/파장계_WLM_연동.md)을 참고하세요.

## 검증

```powershell
dotnet build "DLWC Duo.csproj" -c Release
dotnet run --project "Tests/DLWC Duo.Tests.csproj"
```

테스트는 로컬 TCP/UDP 시뮬레이터와 Avalonia Headless를 사용합니다. 실제 장비에는 접속하지 않습니다. 파장계 테스트(`-- --ui`)는 WLM 시뮬레이터만 사용하며 실제 wlmData.dll을 호출하지 않습니다. UI 스크린샷은 `Tests/artifacts/`에 생성됩니다. Windows의 한글 글꼴(맑은 고딕)을 기준으로 표시를 검증했습니다.

## 작업 기록

- [기존 작업 내용 (이전 이름 DLC_PRO 시절 기록)](Docs/DLC_PRO_작업내용.html)
- [기존 안전성 검토](Docs/검토_수정_2026-09-29.md)
- [연결 경고·다중 레이저·그래프 및 추가 버그 수정](Docs/업데이트_2026-09-30.md)
- [파장계(WS/6) 연동 · LongTerm 창](Docs/파장계_WLM_연동.md)
- [튜닝 계수 교정 · 데모 모드 · LongTerm 기본 단위](Docs/튜닝계수_교정_데모모드_2026-10-01.md)
- [Cs 편광 분광 자동 락](Docs/자동락_2026-12-27.md)
