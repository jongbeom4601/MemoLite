#if DEBUG
using System.Runtime.InteropServices.WindowsRuntime;
using MemoLite.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace MemoLite;

/// <summary>
/// "--screenshots folder": fills a temporary library with sample memos and saves one PNG per
/// screen. The user's own library and session are never opened.
/// </summary>
public sealed partial class MainWindow
{
    private async Task RunScreenshotsAsync(string folder)
    {
        string data = Path.Combine(Path.GetTempPath(), $"MemoLite-shots-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        libraryDirectory = Path.Combine(data, "library");
        try
        {
            await Task.Delay(500);
            (int Days, string Text)[] samples =
            [
                (10, "분기 회고\n잘한 점: 장애 대응 시간 단축"), (9, "휴가 계획\n12/23 ~ 12/27 연차 사용"),
                (6, "서버 접속 정보\n운영 서버는 VPN 연결 후 접속"), (6, "팀장님 지시사항\n[ ] 월말까지 거래처 정산 자료 정리해서 제출"),
                (5, "결제 API 장애\n502 응답 급증. 이전 버전으로 롤백 후 정상화 확인"), (2, "배포 회고 미팅\n참석: 개발팀\n롤백 원인: 배포 전 점검 항목 누락"),
                (2, "보고서 제출\n금요일까지 품질 보고서 제출"), (1, "고객사 미팅 정리\n요구사항: 대시보드에 월별 통계 추가"),
                (1, "오늘 할 일\n[ ] 주간 보고서 작성하기\n[ ] 배포 체크리스트 업데이트"), (0, "거래처 방문 일정\n11/30 월요일 14:00 판교 사옥"),
                (0, "주간 운영회의\n참석: 김 팀장, 이 대리, 박 사원\n안건: 배포 일정 점검, 장애 대응 회고\n결정: 다음 배포는 목요일 오전\n[ ] 금요일까지 장애 보고서 제출"),
            ];
            foreach (var (days, text) in samples.Select(sample => (sample.Days, TextFiles.Normalize(sample.Text))))
                await MemoStore.UpdateAsync(libraryDirectory, store =>
                    MemoStore.Keep(store, [new MemoDraft(null, text.Split('\n')[0].Trim(), text, null)], DateTime.UtcNow.AddDays(-days)));
            await LoadLibraryAsync();
            MemoRecord Find(string title) => libraryData.Memos.Single(memo => memo.Title == title);
            await OpenMemoAsync(Find("주간 운영회의"), pin: true);
            await OpenMemoAsync(Find("오늘 할 일"), pin: true);
            await OpenMemoAsync(Find("거래처 방문 일정"));
            await OpenMemoAsync(Find("주간 운영회의"));
            await ShootAsync(folder, "1-main");
            SearchBox.Text = "배포";
            SearchBox.Focus(FocusState.Programmatic);
            await Task.Delay(300);
            await ShootAsync(folder, "2-search");
            SearchBox.Text = "";
            Navigate("할 일");
            await SetSidebarAsync(true);
            await OpenMemoAsync(Find("오늘 할 일"));
            await ShootAsync(folder, "3-collapsed");
            await SetSidebarAsync(false);
            AnnounceChange(new LabelChange(Find("오늘 할 일").Id, "오늘 할 일", ["회의"], ["할 일"], ["체크박스, '할 일'"]));
            RefreshMemoViews();
            await ShootAsync(folder, "4-category");
            HideToast();
            await OpenMemoAsync(Find("배포 회고 미팅"));
            Navigate(CalendarFilter);
            PickDay(DateOnly.FromDateTime(DateTime.Today.AddDays(-2)));
            await ShootAsync(folder, "5-calendar");
            Navigate(AllFilter);
            SetListWidth(400);
            ListEdge.Show(true);
            VisualStateManager.GoToState(MaximizeButton, "PointerOver", false);
            VisualStateManager.GoToState(CloseButton, "PointerOver", false);
            await ShootAsync(folder, "7-resized-hover");
            SetListWidth(ListWidth);
            ListEdge.Show(false);
            VisualStateManager.GoToState(MaximizeButton, "Normal", false);
            VisualStateManager.GoToState(CloseButton, "Normal", false);
            Root.RequestedTheme = ElementTheme.Dark;
            Navigate(AllFilter);
            await ShootAsync(folder, "6-dark");
            await File.WriteAllTextAsync(Path.Combine(folder, "result.txt"), "SUCCESS");
        }
        catch (Exception error) { await File.WriteAllTextAsync(Path.Combine(folder, "result.txt"), "FAIL " + error); }
        finally
        {
            libraryReady = false;
            keepTimer.Stop();
            try { Directory.Delete(data, true); } catch (IOException) { }
            allowClose = true;
            Close();
        }
    }

    private async Task SetSidebarAsync(bool collapsed) { SetSidebarCollapsed(collapsed); await Task.Delay(50); }

    private async Task ShootAsync(string folder, string name)
    {
        await Task.Delay(700);
        Root.UpdateLayout();
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(Root);
        byte[] pixels = (await bitmap.GetPixelsAsync()).ToArray();
        using var stream = File.Open(Path.Combine(folder, name + ".png"), FileMode.Create);
        using var target = stream.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, target);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }
}
#endif
