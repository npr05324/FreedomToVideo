using System.IO;
using System.Windows;
using System.Windows.Controls;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Services;
using FreedomToVideo.ViewModels;
using FreedomToVideo.Views;

namespace AutoScanRunner;

/// <summary>
/// Opens a synthetic clip tagged by an AI video generator and a clean clip in the real main window
/// and checks that only the tagged one raises the AI generation/manipulation banner.
/// </summary>
internal static class AiManipulationWarning
{
    public static bool Verify()
    {
        string tagged = Path.Combine(Path.GetTempPath(), $"ftv-aigen-{Guid.NewGuid():N}.mp4");
        string clean = Path.ChangeExtension(tagged, ".clean.mp4");
        try
        {
            MakeClip(tagged, "Created with OpenAI Sora");
            MakeClip(clean, null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return false;
        }

        var application = AppSnapshot.CreateTestApplication();
        var frame = new System.Windows.Threading.DispatcherFrame();
        bool passed = false;
        application.Dispatcher.BeginInvoke(async () =>
        {
            string settingsPath = Path.Combine(Path.GetTempPath(), $"ftv-aigen-{Guid.NewGuid():N}.json");
            MainWindow? main = null;
            try
            {
                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                main = new MainWindow(settings)
                {
                    WindowState = WindowState.Normal, Width = 1024, Height = 640, ShowInTaskbar = false, ShowActivated = false
                };
                main.Show();
                var vm = (MainViewModel)main.DataContext;
                vm.DefaultPreOpenAnalysisMode = PreOpenAnalysisMode.Skip;

                AiManipulationResult taggedResult = await OpenAndWaitAsync(vm, tagged);
                if (taggedResult.RiskScore < MainViewModel.AiManipulationWarnThreshold || !taggedResult.DetectedAiTools.Contains("Sora"))
                    throw new InvalidOperationException($"The AI tag was not detected (risk {taggedResult.RiskScore}).");
                await Task.Delay(100);
                if (!vm.HasAiManipulationWarning || !vm.AiManipulationBannerText.Contains("Sora", StringComparison.Ordinal) ||
                    main.FindName("AiManipulationBanner") is not Border { IsVisible: true })
                    throw new InvalidOperationException("The AI manipulation banner was not shown in the main window.");
                if (!vm.ShowAiManipulationDetailsCommand.CanExecute(null))
                    throw new InvalidOperationException("The details action is not available for the warning.");
                if (!vm.AiManipulationBannerText.Contains("근거: AI 도구 기록", StringComparison.Ordinal) ||
                    !vm.AiManipulationBannerText.Contains("최종 판단은 사용자 본인", StringComparison.Ordinal))
                    throw new InvalidOperationException("The banner does not state the basis and that the user makes the final judgement.");
                string details = MainViewModel.BuildAiManipulationDetailsText(taggedResult);
                foreach (string required in new[] { "■ 판정 근거", "AI 도구 기록 (+65점)", "의미:", "Sora", "■ 판정 방법", "■ 최종 판단은 사용자 본인이 해야 합니다" })
                    if (!details.Contains(required, StringComparison.Ordinal))
                        throw new InvalidOperationException($"The warning dialog text is missing '{required}'.");
                if (Environment.GetEnvironmentVariable("FTV_PRINT_AI_WARNING") == "1")
                    Console.WriteLine(vm.AiManipulationBannerText + Environment.NewLine + details);
                vm.DismissAiManipulationWarningCommand.Execute(null);
                if (vm.HasAiManipulationWarning)
                    throw new InvalidOperationException("Dismissing did not hide the AI manipulation banner.");
                Console.WriteLine($"PASS: an AI-generator-tagged clip shows the manipulation warning (risk {taggedResult.RiskScore}).");

                AiManipulationResult cleanResult = await OpenAndWaitAsync(vm, clean);
                await Task.Delay(100);
                if (cleanResult.RiskScore >= MainViewModel.AiManipulationWarnThreshold || vm.HasAiManipulationWarning ||
                    main.FindName("AiManipulationBanner") is Border { IsVisible: true })
                    throw new InvalidOperationException($"A clean clip raised the AI manipulation warning (risk {cleanResult.RiskScore}).");
                Console.WriteLine($"PASS: a clean clip does not show the manipulation warning (risk {cleanResult.RiskScore}).");
                passed = true;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                main?.Close();
                File.Delete(settingsPath);
                frame.Continue = false;
            }
        });
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        File.Delete(tagged);
        File.Delete(clean);
        return passed;
    }

    private static async Task<AiManipulationResult> OpenAndWaitAsync(MainViewModel vm, string clip)
    {
        var done = new TaskCompletionSource<AiManipulationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<AiManipulationResult> handler = (_, r) => done.TrySetResult(r);
        vm.AiManipulationChecked += handler;
        try
        {
            await vm.OpenFileAsync(clip);
            if (!vm.HasMedia) throw new InvalidOperationException("The fixture did not open.");
            Task finished = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(60)));
            if (finished != done.Task) throw new TimeoutException("The AI manipulation check did not finish.");
            return await done.Task;
        }
        finally
        {
            vm.AiManipulationChecked -= handler;
        }
    }

    private static void MakeClip(string output, string? comment)
    {
        string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg is unavailable.");
        var args = new List<string>
        {
            "-f", "lavfi", "-i", "color=0x506070:s=320x180:r=10:d=3",
            "-c:v", "libx264", "-pix_fmt", "yuv420p"
        };
        if (comment is not null) args.AddRange(new[] { "-metadata", "comment=" + comment });
        args.Add(output);
        var run = new FfmpegRunner().RunAsync(ffmpeg, args).GetAwaiter().GetResult();
        if (!run.Success) throw new InvalidOperationException(run.Message);
    }
}
