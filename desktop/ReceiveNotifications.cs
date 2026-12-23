using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed class Receipt(string device, int task, string name, int count)
    {
        internal readonly string Device = device;
        internal int TaskId = task;
        internal string Name = name;
        internal int Count = count;
        internal long? Total;
        internal string Icon = "incoming";
        internal ToastCard? Toast;
        internal TextBlock Percentage = null!;
        internal TextBlock Amounts = null!;
        internal bool AwaitingCreation;
        internal bool Cancelling;
        internal bool Finished;
        internal (string Device, int Task) Key => (Device, TaskId);
        internal string Files => Count > 0 ? $"{Count} 个文件" : "文件";
    }

    private readonly Dictionary<(string Device, int Task), Receipt> receipts = [];
    private Receipt? lastSuccess;

    private void OpenReceivedTasks()
    {
        Reopen([], refreshHome: false);
        OpenTool(ShareNav, PageSection.Tasks);
    }

    private void RemoveReceiveNotices(string[]? devices)
    {
        foreach (var key in requests.Keys.Where(key => devices == null || devices.Contains(key.Device)).ToArray())
        {
            requests.Remove(key);
            if (receipts.Remove(key, out var pending)) DismissToast(pending.Toast);
        }
        if (devices == null)
        {
            foreach (var receipt in receipts.Values.ToArray()) DismissToast(receipt.Toast);
            receipts.Clear();
            lastSuccess = null;
        }
        DisplayRequests();
    }

    private void ClearPreviousSuccess()
    {
        if (lastSuccess == null) return;
        DismissToast(lastSuccess.Toast);
        lastSuccess = null;
    }

    private void ShowReceiveRequest(Incoming request)
    {
        ClearPreviousSuccess();
        var receipt = new Receipt(request.DeviceId, request.TaskId, request.Name, request.Count) { Icon = request.Icon };
        var previous = receipts.GetValueOrDefault(receipt.Key);
        receipts[receipt.Key] = receipt;
        void Answer(bool accept) => RunReceiveCommand(receipt, () => AnswerRequest(request, accept));
        var toast = CreateToast("share", "小米互传", $"{request.Name} 想发送 {receipt.Files}", 30,
            OpenReceivedTasks, ("接收", () => Answer(true)), ("拒绝", () => Answer(false)));
        toast.Body.Children.Add(toast.Detail);
        string title = request.Count == 1 ? request.Files : receipt.Files;
        var detail = new TextBlock { Text = $"接收请求{ReceiveSize(request.Total)}", Style = (Style)Root.Resources["Detail"] };
        var files = Compact.Summary(Art.Icon(receipt.Icon, 36), title, detail, titleLines: 4);
        files.Style = (Style)Root.Resources["CompactPanel"];
        toast.Body.Children.Add(files);
        toast.Body.Children.Add(toast.Actions);
        receipt.Toast = PresentToast(previous?.Toast, toast);
    }

    private async void RunReceiveCommand(Receipt receipt, Func<Task> command)
    {
        var toast = receipt.Toast!;
        if (!toast.Enabled || !toasts.Contains(toast)) return;
        toast.Enabled = false;
        try
        {
            await command();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Thrift.TException
            or UnauthorizedAccessException or OperationCanceledException or JsonException or KeyNotFoundException
            or InvalidDataException or FormatException or OverflowException or TimeoutException)
        {
            if (quitting || !manager.Listening) return;
            ShowToast(null, "warning", "小米互传操作失败", error.Message, 8, OpenReceivedTasks);
        }
        finally
        {
            if (receipt.Toast == toast && !receipt.Cancelling) toast.Enabled = true;
        }
    }

    private async Task AnswerRequest(Incoming request, bool accept)
    {
        var key = (request.DeviceId, request.TaskId);
        if (!ReferenceEquals(requests.GetValueOrDefault(key), request))
            throw new InvalidOperationException("请求已更新，请重新核对。");
        if (!manager.Listening && !receipts.ContainsKey(key))
        {
            await manager.InvokeAsync(accept ? "midrop.receiveTask" : "midrop.rejectTask",
                accept ? request.Accept() : request.Reject());
            if (ReferenceEquals(requests.GetValueOrDefault(key), request)) requests.Remove(key);
            DisplayRequests();
            return;
        }
        if (!receipts.TryGetValue(key, out var receipt))
        {
            receipt = new Receipt(request.DeviceId, request.TaskId, request.Name, request.Count) { Icon = request.Icon };
            receipts.Add(key, receipt);
        }
        requests.Remove(key);
        DisplayRequests();
        receipt.AwaitingCreation = accept;
        receipt.Total = request.Total;
        if (accept) ShowReceiving(receipt);
        else DismissToast(receipt.Toast);
        bool Current() => receipts.GetValueOrDefault(key) == receipt && !receipt.Finished;
        try
        {
            string command = accept ? "midrop.receiveTask" : "midrop.rejectTask";
            object parameters = accept ? request.Accept() : request.Reject();
            await manager.InvokeSessionAsync(command, parameters, Current);
        }
        catch
        {
            if (Current() && (!accept || receipt.AwaitingCreation))
            {
                receipts.Remove(key);
                DismissToast(receipt.Toast);
                requests[key] = request;
                DisplayRequests();
            }
            throw;
        }
        if (!Current()) return;
        if (!accept) receipts.Remove(key);
        refreshTasks = true;
        if (!changes.IsEnabled) changes.Start();
    }

    private async Task CancelReceipt(Receipt receipt)
    {
        if (receipt.AwaitingCreation || receipt.Cancelling || receipt.Finished) return;
        var key = receipt.Key;
        receipt.Cancelling = true;
        void SetEnabled(bool enabled)
        {
            if (receipt.Toast != null) receipt.Toast.Enabled = enabled;
            if (taskDetails.TryGetValue(key, out var task)) task.Cancel.IsEnabled = enabled;
        }
        bool Current() => receipts.GetValueOrDefault(key) == receipt && !receipt.Finished;
        SetEnabled(false);
        try
        {
            await manager.InvokeSessionAsync("midrop.cancelTask",
                new { deviceId = key.Device, taskId = key.Task, allTask = false }, Current);
        }
        catch
        {
            if (Current())
            {
                receipt.Cancelling = false;
                SetEnabled(true);
            }
            throw;
        }
    }

    private void ShowReceiving(Receipt receipt)
    {
        void Cancel() => RunReceiveCommand(receipt, () => CancelReceipt(receipt));
        var toast = CreateToast("share", $"正在接收 {receipt.Files}", $"来自 {receipt.Name}", 0,
            OpenReceivedTasks, ("取消接收", Cancel));
        toast.Enabled = !receipt.AwaitingCreation && !receipt.Cancelling;
        receipt.Percentage = new TextBlock { FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        receipt.Amounts = new TextBlock { Style = (Style)Root.Resources["Detail"],
            Text = receipt.Total is long total ? SendSelection.Size(total) : "" };
        toast.Body.Children.Add(Compact.Pair(toast.Detail, receipt.Percentage));
        toast.Body.Children.Add(toast.Progress);
        toast.Body.Children.Add(Compact.Pair(receipt.Amounts, toast.Actions));
        receipt.Toast = PresentToast(receipt.Toast, toast);
    }

    private void UpdateReceiveNotice(string method, TransferUpdate update)
    {
        if (update.Receiving == false || update.TaskId <= 0) return;
        var key = (update.Device, update.TaskId);
        bool created = method == "smartshare.midrop.event.taskCreated";
        if (!receipts.TryGetValue(key, out var receipt))
        {
            if (update.Receiving != true || lastSuccess?.Key == key) return;
            if (created)
                receipt = receipts.Values.LastOrDefault(item => item.Device == update.Device && item.AwaitingCreation);
            if (receipt != null)
            {
                receipts.Remove(receipt.Key);
                receipt.TaskId = update.TaskId;
            }
            else receipt = new Receipt(update.Device, update.TaskId, $"设备 {update.Device}", 0) { Icon = update.Icon ?? "incoming" };
            receipts[key] = receipt;
            ClearPreviousSuccess();
        }
        if (receipt.Finished) return;
        if (!string.IsNullOrWhiteSpace(update.Name)) receipt.Name = update.Name;
        if (update.Count is > 0) receipt.Count = update.Count.Value;
        if (update.Metadata is { } task && (created || !string.IsNullOrWhiteSpace(FileArt.FirstName(task))))
            receipt.Total ??= TransferFacts.Size(task);
        if (created) receipt.AwaitingCreation = false;
        if (update.State is >= 6 and <= 12)
        {
            FinishReceipt(receipt, update.State.Value, update.Error);
            return;
        }
        if (requests.ContainsKey(key) && update.State is null or <= 2) return;
        if (receipt.Toast == null || receipt.Toast.Progress.Visibility != Visibility.Visible || created)
            ShowReceiving(receipt);
        if (update.Progress is { } progress)
        {
            var toast = receipt.Toast!;
            toast.Progress.IsIndeterminate = false;
            toast.Progress.Value = progress.Fraction;
            receipt.Total = progress.Total;
            receipt.Percentage.Text = $"{progress.Fraction:P0}";
            receipt.Amounts.Text = TransferAmounts(progress.Current, progress.Total);
            toast.Detail.Text = $"来自 {receipt.Name}";
            ToolTipService.SetToolTip(toast.Detail, toast.Detail.Text);
        }
    }

    private void FinishReceipt(Receipt receipt, int state, int? error)
    {
        receipt.Finished = true;
        receipt.AwaitingCreation = false;
        if (state == 12)
        {
            ClearPreviousSuccess();
            lastSuccess = receipt;
            void Open(bool file) => RunReceiveCommand(receipt, async () =>
            {
                bool Current() => lastSuccess == receipt && toasts.Contains(receipt.Toast!);
                if (file)
                {
                    Reopen([]);
                    if (!await Confirm("打开最后收到的文件？", "小米互传只能打开最近收到的文件。请确认来源可信；如有多个任务，建议先打开文件夹核对。", "打开", Root.XamlRoot)) return;
                }
                if (!Current()) throw new InvalidOperationException("收件已更新，请在接收文件夹中查看。");
                await manager.InvokeSessionAsync(file ? "midrop.executeFile" : "midrop.downloadFileExplorer", new { }, Current);
                DismissToast(receipt.Toast);
            });
            receipt.Toast = ShowToast(receipt.Toast, "success", $"已接收 {receipt.Files}", $"来自 {receipt.Name}{ReceiveSize(receipt.Total)}", 30,
                OpenReceivedTasks, ("打开文件夹", () => Open(false)), ("查看文件", () => Open(true)));
        }
        else
        {
            var (icon, message) = state switch
            {
                7 => ("warning", "连接超时"),
                6 or 8 or 9 or 10 when receipt.Cancelling => ("tasks", "已取消接收"),
                8 or 9 => ("tasks", "对方已取消传输"),
                10 => ("warning", "接收已中断"),
                11 => ("tasks", "已拒绝接收请求"),
                _ => ("warning", error.HasValue ? TransferFailure(error.Value) : "接收失败")
            };
            receipt.Toast = ShowToast(receipt.Toast, icon, "小米互传", $"{message} · {receipt.Name}", 8, OpenReceivedTasks);
        }
        receipt.Toast.Dismissed = () => receipts.Remove(receipt.Key);
    }
}
