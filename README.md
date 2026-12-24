# NKExplorer

NyanKatSoft의 Windows 파일 관리자입니다. 저장소에 남아 있는 File Pilot 디컴파일 결과는 빌드 가능한 소스가 아니므로, 실행 프로그램은 별도의 C#/.NET 프로젝트로 작성했습니다. 기존 분석 자료는 `decompiled/`에 보존합니다.

## 실행

Windows x64용 자체 포함 빌드는 `artifacts/NKExplorer-win-x64/NKExplorer.exe`를 실행합니다. 이 폴더는 실행 파일과 함께 제공되는 런타임 파일이 필요합니다. .NET을 별도로 설치할 필요는 없습니다.

## 주요 기능

- 한글·일본어·이모지 경로, 긴 경로, 한글 메뉴
- 탭과 방문 기록, 마지막 탭 복원, 폴더 즐겨찾기, 숨김 항목 표시
- 파일·폴더 열기, 만들기, 복사·이동·이름 변경·삭제, 끌어서 놓기
- `보기 → 목록` / `보기 → 타일` 전환. 미디어 썸네일과 해상도·재생 시간 표시
- 목록 열을 눌러 이름, 수정 날짜, 유형, 크기로 정렬. 검색창은 현재 폴더의 이름을 필터링
- Windows 셸 우클릭 메뉴. 기본적으로 즐겨찾기 명령을 위에 두고 나머지는 `더 보기`에 접음

우클릭 메뉴에서 `더 보기`를 열고 원하는 명령을 다시 우클릭한 후 `즐겨찾기에 추가`를 선택하면 다음부터 위쪽에 표시됩니다. 즐겨찾기 항목을 다시 우클릭하면 제거할 수 있습니다. 일부 Windows 또는 타사 셸 확장은 `Windows 원본 메뉴`에서 사용해야 하며, 타사 확장 이름은 제공된 언어로 표시될 수 있습니다.

썸네일, 해상도, 재생 시간은 Windows에 설치된 셸 처리기와 코덱이 제공하는 경우에 표시됩니다. 해당 형식을 읽지 못하는 환경에서는 빈 값이나 기본 아이콘이 표시됩니다. 미디어 정보는 화면에 보이는 항목부터 백그라운드에서 가져옵니다.

| 단축키 | 기능 |
| --- | --- |
| `Ctrl+T` / `Ctrl+W` | 탭 열기 / 닫기 |
| `Alt+←` / `Alt+→` / `Alt+↑` | 뒤로 / 앞으로 / 상위 폴더 |
| `Ctrl+L` / `Ctrl+F` | 주소 입력 / 현재 폴더 필터 |
| `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | 복사 / 잘라내기 / 붙여넣기 |
| `Ctrl+Shift+C` | 선택 항목 경로 복사 |
| `Ctrl+Shift+N` | 새 폴더 |
| `F2` / `Delete` / `F5` | 이름 변경 / 삭제 / 새로 고침 |

설정은 `%APPDATA%\NyanKatSoft\NKExplorer\settings.json`에 저장합니다. 이전 제품의 설정을 자동으로 가져오지는 않습니다.

## 빌드와 검증

.NET 10 SDK가 필요합니다. PowerShell에서:

```powershell
dotnet build src/NKExplorer/NKExplorer.csproj -c Release
dotnet run --project tests/NKExplorer.SmokeTests -c Release
dotnet publish src/NKExplorer/NKExplorer.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o artifacts/NKExplorer-win-x64
```

폴더 열거와 메모리 내 검색·정렬을 측정하려면 다음을 실행합니다. 생성과 정리, 워밍업 시간은 결과에서 제외됩니다. 결과는 해당 컴퓨터의 절대 시간이며 기존 제품과의 비교는 아닙니다.

```powershell
dotnet run --project benchmarks/NKExplorer.Benchmarks -c Release -- 10000 7
```

코드는 폴더 열거·정렬(`Core`), 화면과 미리보기 캐시(`UI`), 미디어 정보(`Media`), Windows 셸 메뉴(`Shell`), 파일 작업(`FileOperations`), 설정(`Configuration`)으로 나뉩니다. 폴더 목록은 가상 목록과 비동기 열거를 사용하고, 필터와 정렬은 이미 읽은 스냅샷에 적용합니다.

## 현재 범위

이 프로젝트는 사용 가능한 새 파일 관리자이며 디컴파일된 프로그램의 모든 기능을 복원한 완전한 대체품은 아닙니다. 원본의 분할 창, 미리보기 검사기, 상세 검색, 각종 고급 설정 등은 아직 구현하지 않았습니다. 성능도 원본 실행 파일과 비교 측정하지 않았습니다.
