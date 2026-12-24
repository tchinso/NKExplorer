# NKExplorer

NyanKatSoft의 Windows 파일 관리자입니다. 화면은 AvaloniaUI로 만들었고, Windows 셸 메뉴·아이콘·썸네일·파일 작업은 Windows API를 직접 사용합니다. 저장소에 남아 있는 File Pilot 디컴파일 결과는 빌드 가능한 소스가 아니므로, 실행 프로그램은 별도의 C#/.NET 프로젝트로 작성했습니다. 기존 분석 자료는 `decompiled/`에 보존합니다.

## 실행

- `dist\NKExplorer-Standalone.exe`: .NET을 설치하지 않아도 실행되는 단일 파일(자체 포함, x64)입니다. 옆에 DLL이 필요 없으며, Windows x64에서만 동작합니다.
- `dist\NKExplorer-Setup.exe`: 같은 실행 파일을 설치하는 Inno Setup 설치 관리자입니다. 관리자 권한 없이 `%LOCALAPPDATA%\Programs\NKExplorer`에 설치하고, 시작 메뉴 바로 가기와 선택적 바탕 화면 바로 가기, 제거 프로그램, 설치 후 실행을 제공합니다. 설정 폴더는 설치·제거 과정에서 건드리지 않습니다.

단일 파일 실행 파일은 시작할 때 .NET 런타임과 네이티브 구성 요소를 사용자 임시 폴더의 `.net\NKExplorer` 아래에 풀어서 실행합니다(표준 .NET 단일 파일 동작). 임시 폴더에 쓸 수 없는 환경에서는 `TEMP`/`TMP`를 쓰기 가능한 폴더로 지정해 실행하세요.

## 주요 기능

- 한글·일본어·이모지 경로, 긴 경로, 한글 메뉴, 밝은/어두운 시스템 테마를 따르는 화면
- 파일 이름 옆에 Windows가 제공하는 실제 아이콘 표시. 이미지·문서·압축 파일·실행 파일·폴더를 구별하며, 아이콘을 가져오기 전에도 유형별 기본 아이콘이 즉시 표시됩니다
- 탭과 방문 기록, 마지막 탭 복원, 폴더 즐겨찾기, 숨김 항목 표시
- 파일·폴더 열기, 만들기, 복사·이동·이름 변경·삭제, 끌어서 놓기, Explorer와 호환되는 클립보드
- `보기 → 목록` / `보기 → 타일` 전환. 미디어 섬네일과 해상도·재생 시간 표시
- 목록 열을 눌러 이름, 수정 날짜, 유형, 크기로 정렬. 검색창은 현재 폴더의 이름을 필터링
- Windows 셸 우클릭 메뉴. 기본적으로 즐겨찾기 명령을 위에 두고 나머지는 `더 보기`에 접음

우클릭 메뉴에서 `더 보기`를 열고 원하는 명령을 다시 우클릭한 후 `즐겨찾기에 추가`를 선택하면 다음부터 위쪽에 표시됩니다. 즐겨찾기 항목을 다시 우클릭하면 제거할 수 있습니다. 일부 Windows 또는 타사 셸 확장은 `Windows 원본 메뉴`에서 사용해야 하며, 타사 확장 이름은 제공된 언어로 표시될 수 있습니다.

썸네일, 해상도, 재생 시간은 Windows에 설치된 셸 처리기와 코덱이 제공하는 경우에 표시됩니다. 해당 형식을 읽지 못하는 환경에서는 빈 값이나 기본 아이콘이 표시됩니다. 미디어 정보는 화면에 보이는 항목부터 백그라운드에서 가져옵니다.

| 단축키 | 기능 |
| --- | --- |
| `Ctrl+T` / `Ctrl+W` | 탭 열기 / 닫기 |
| `Alt+←` / `Alt+→` / `Alt+↑` | 뒤로 / 앞으로 / 상위 폴더 |
| `Ctrl+L` / `Alt+D` | 주소 입력 |
| `Ctrl+F` / `Esc` | 현재 폴더 필터 / 목록으로 포커스 복귀 |
| `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | 복사 / 잘라내기 / 붙여넣기 |
| `Ctrl+Shift+C` | 선택 항목 경로 복사 |
| `Ctrl+Shift+N` / `F2` / `Delete` / `F5` | 새 폴더 / 이름 변경 / 삭제 / 새로 고침 |
| `Enter` / `Backspace` / `Ctrl+A` | 열기 / 상위 폴더 / 모두 선택 |
| `Shift+F10` / `Apps` 키 | 셸 우클릭 메뉴 |

## 설정 위치와 복구

설정은 다음 순서로 찾고 저장합니다. JSON 스키마는 기존과 같습니다.

1. `%APPDATA%\NyanKatSoft\NKExplorer\settings.json`
2. `%LOCALAPPDATA%\NyanKatSoft\NKExplorer\settings.json`
3. `%USERPROFILE%\.NKExplorer\settings.json`
4. `<실행 파일 폴더>\.NKExplorer\<현재 Windows 사용자 SID>\settings.json`

네 번째 후보는 앞의 세 후보에 모두 저장할 수 없을 때만 쓰는 마지막 수단입니다. 실행 파일과 같은 폴더에 두고 사용자 SID로 다시 나누므로, 여러 사용자가 함께 쓰는 설치 폴더에서도 설정이 섞이지 않습니다. 현재 사용자 SID를 읽을 수 없거나 실행 파일 폴더가 로컬 절대 경로가 아니면(네트워크 공유 실행 등) 이 후보는 만들지 않습니다. 파일은 앞의 후보가 모두 실패한 뒤에만 만듭니다.

시작할 때는 후보 중 정상적으로 읽히는 설정 파일 가운데 가장 최근에 수정된 것을 사용합니다(시각이 같으면 앞 순서). 새로 저장할 때는 마지막으로 성공한 위치를 먼저 시도하고, 디렉터리 생성·임시 파일 쓰기·같은 폴더 안의 이름 바꾸기(원자적 교체)가 `UnauthorizedAccessException`, `IOException`, `SecurityException`으로 실패하면 다음 후보로 넘어갑니다. 기존에 정상 저장된 다른 후보의 파일은 지우지 않습니다.

모든 후보에 저장할 수 없으면 변경 사항은 현재 실행 중에만 메모리에 유지되고, 연속 실패 기간에 한 번만 `설정을 저장할 수 없습니다. 변경 사항은 현재 실행 중에만 유지됩니다.`라고 알립니다. 같은 실패로 즐겨찾기마다 경고를 반복하지 않으며, 종료도 막지 않습니다. 다음 저장에서 다시 시도하고 성공하면 경고 상태가 해제됩니다. 이전 제품의 설정을 자동으로 가져오지는 않습니다.

## 빌드와 검증

.NET 10 SDK와(설치 관리자를 만들려면) Inno Setup 6이 필요합니다. PowerShell에서 저장소 루트 기준:

```powershell
dotnet build .\NKExplorer.csproj -c Release
dotnet run --project .\tests\NKExplorer.SmokeTests -c Release
.\build\Publish.ps1
```

`build\Publish.ps1`는 로컬 `.tools\dotnet10` SDK와 `%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`를 우선 사용하고 PATH의 도구도 지원합니다. 하나의 검증된 단일 파일 publish 결과를 `dist\NKExplorer-Standalone.exe`로 복사하고, 같은 실행 파일을 `installer\NKExplorer.iss`로 컴파일한 설치 관리자를 `dist\NKExplorer-Setup.exe`로 복사합니다. 빌드는 `artifacts\publish-<시각>`에 임시로 만들고, 실패하면 `dist`에 새 파일을 남기지 않습니다. 설치 관리자의 소스는 `installer\NKExplorer.iss`이며 `ISCC /DSourceExe=<단일 파일> installer\NKExplorer.iss`로 직접 컴파일할 수도 있습니다.

개발 환경의 `%TEMP%`가 쓰기 금지된 경우 `build\Publish.ps1`가 자신의 프로세스 안에서만 `TEMP`/`TMP`를 `.tools\buildtemp`로 바꿔 MSBuild를 실행합니다. 배포 파일은 이 우회에 의존하지 않습니다.

폴더 열거와 메모리 내 검색·정렬을 측정하려면 다음을 실행합니다. 생성과 정리, 워밍업 시간은 결과에서 제외됩니다. 결과는 해당 컴퓨터의 절대 시간이며 기존 제품과의 비교는 아닙니다.

```powershell
dotnet run --project benchmarks/NKExplorer.Benchmarks -c Release -- 10000 7
```

코드는 폴더 열거·정렬(`Core`), 화면과 미리보기 캐시(`UI`), 미디어 정보(`Media`), Windows 셸 메뉴(`Shell`), 파일 작업(`FileOperations`), 설정(`Configuration`)으로 나뉩니다. 화면(`UI/MainWindow`, `UI/ExplorerView`, `UI/Theme`)은 AvaloniaUI이며, 폴더 목록은 가상 목록과 비동기 열거를 사용하고, 필터와 정렬은 이미 읽은 스냅샷에 적용합니다. WinForms 형식은 STA 셸 메뉴 메시지 루프, Windows 클립보드, 셸 이미지 추출에만 남아 있습니다.

## 현재 범위

이 프로젝트는 사용 가능한 새 파일 관리자이며, 디컴파일된 프로그램의 모든 기능을 복원한 완전한 대체품은 아닙니다. 원본의 분할 창, 미리보기 검사기, 상세 검색, 각종 고급 설정 등은 아직 구현하지 않았습니다. 성능도 원본 실행 파일과 비교 측정하지 않았습니다.
