using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Concurrent;
using System.Text.Json;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed class PhoneCall(string device, string address, string name)
    {
        internal readonly string Device = device;
        internal readonly string Address = address;
        internal readonly string Name = name;
        internal bool Answered;
        internal bool Muted;
        internal string Duration = "00:00";
        internal ToastCard? Toast;
        internal string Status => Answered ? $"正在通话中 | {Duration}" : $"来自{Name}";
        internal string Number => Address.Length == 11 && Address.All(char.IsDigit)
            ? $"{Address[..3]} {Address[3..7]} {Address[7..]}" : Address;
    }

    private readonly Dictionary<string, PhoneCall> phoneCalls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Address, string Name)> phoneContacts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> phoneRevisions = new(StringComparer.OrdinalIgnoreCase);
    private ToastCard? phoneWarning;

    private bool OnPhone(string device) => phoneCalls.TryGetValue(device, out var call) && call.Answered;

    private void ClearPhoneCalls()
    {
        phoneRevisions.Clear();
        phoneContacts.Clear();
        foreach (var call in phoneCalls.Values) DismissToast(call.Toast);
        phoneCalls.Clear();
        DismissToast(phoneWarning);
    }

    private void ReceivePhoneEvent(ListenerQueue queue, string method, JsonElement data)
    {
        var source = new DeviceEntry(data);
        if (data.ValueKind != JsonValueKind.Object || source.Find("deviceId") is not { } device) return;
        string address = source.Find("address") ?? string.Empty;
        object? revision = null;
        if (method is "phoneToastShow" or "teleActive") phoneRevisions[device] = revision = new object();
        else if (method == "phoneToastClose") phoneRevisions.TryRemove(device, out _);

        queue.TryEnqueue(async () =>
        {
            var session = manager.TelephoneSession;
            if (!await session || session != manager.TelephoneSession || quitting || !manager.Listening) return;
            phoneCalls.TryGetValue(device, out var call);
            bool wasActive = call?.Answered == true;
            switch (method)
            {
                case "phoneToastShow":
                    var previous = call?.Toast;
                    bool answered = EventFlag(data, "isAnswered");
                    if (call == null || !answered || call.Address != address)
                        phoneCalls[device] = call = new PhoneCall(device, address, source.Find("deviceName") ?? "手机");
                    call.Answered = answered;
                    ShowPhoneCall(call, previous, revision!);
                    break;
                case "teleActive" when call != null:
                    call.Answered = true;
                    ShowPhoneCall(call, call.Toast, revision!);
                    break;
                case "contactNameUpdate":
                    if (call != null && address.Length != 0 && address != call.Address) return;
                    if (source.Find("contactName") is { } contact) phoneContacts[device] = (address, contact);
                    else phoneContacts.Remove(device);
                    if (call != null) call.Toast!.Title.Text = Caller(call);
                    return;
                case "teleTimeUpdate" when call is { Answered: true }:
                    uint.TryParse(source.Find("minutes"), out uint minutes);
                    uint.TryParse(source.Find("seconds"), out uint seconds);
                    if (!data.TryGetProperty("minutes", out _) && !data.TryGetProperty("seconds", out _) &&
                        uint.TryParse(source.Find("duration"), out uint duration))
                    {
                        minutes = duration / 60;
                        seconds = duration % 60;
                    }
                    call.Duration = $"{minutes:D2}:{Math.Min(seconds, 59u):D2}";
                    call.Toast!.Detail.Text = call.Status;
                    ToolTipService.SetToolTip(call.Toast.Detail, call.Status);
                    return;
                case "phoneToastClose":
                    phoneContacts.Remove(device);
                    phoneCalls.Remove(device);
                    DismissToast(call?.Toast);
                    break;
                case "teleToast":
                    if (int.TryParse(source.Find("exceptionId", "type"), out int reason)) ShowPhoneWarning(reason, wasActive);
                    return;
                default:
                    return;
            }
            if (wasActive != OnPhone(device) && lastDevices is { } devices) DisplayDevices(devices, lastCached);
        });
    }

    private string Caller(PhoneCall call)
    {
        if (phoneContacts.TryGetValue(call.Device, out var contact) &&
            (contact.Address.Length == 0 || contact.Address == call.Address)) return contact.Name;
        return call.Address.Length == 0 ? "未知号码" : call.Number;
    }

    private void ShowPhoneCall(PhoneCall call, ToastCard? previous, object revision)
    {
        string deviceId = call.Device;
        bool Current() => manager.Listening && manager.TelephoneReady && !quitting &&
            phoneRevisions.TryGetValue(deviceId, out var latest) && latest == revision;
        void Act(string command, string label)
        {
            if (!Current() || !call.Toast!.Enabled) return;
            var card = call.Toast;
            card.Enabled = false;
            RunNoticeAction(label + "失败", Current, async () =>
            {
                try
                {
                    bool silence = !call.Muted;
                    object parameters = command == "silence" ? new { deviceId, silence } : new { deviceId };
                    await manager.InvokeSessionAsync("telephoneCooperation." + command, parameters, Current);
                    if (Current() && command == "silence")
                    {
                        call.Muted = silence;
                        UpdateMicrophone(card, silence);
                    }
                }
                finally
                {
                    if (Current()) card.Enabled = true;
                }
            });
        }

        var toast = call.Answered
            ? ShowToast(previous, "telephoneCooperation", Caller(call), call.Status, null, null,
                ("静音", () => Act("silence", call.Muted ? "取消静音" : "静音")), ("挂断", () => Act("hangup", "挂断")))
            : ShowToast(previous, "telephoneCooperation", Caller(call), call.Status, null, null,
                ("接听", () => Act("answer", "接听")), ("拒接", () => Act("reject", "拒接")));
        call.Toast = toast;
        toast.Close.Visibility = Visibility.Collapsed;
        if (call.Answered) UpdateMicrophone(toast, call.Muted);
        else PhoneButton(toast, 0, "接听", "\uE717");
        PhoneButton(toast, 1, call.Answered ? "挂断" : "拒接", "\uE778");
    }

    private static void UpdateMicrophone(ToastCard toast, bool muted) =>
        PhoneButton(toast, 0, muted ? "取消静音" : "静音", muted ? "\uE720" : "\uEC54");

    private static void PhoneButton(ToastCard toast, int index, string label, string glyph)
    {
        var button = (Button)toast.Actions.Children[index];
        AutomationProperties.SetName(button, label);
        button.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { new FontIcon { Glyph = glyph, FontSize = 16 }, new TextBlock { Text = label } }
        };
    }

    private void ShowPhoneWarning(int reason, bool active)
    {
        string? detail = reason switch
        {
            1 when active => "通话已在其他设备上接听",
            2 => "麦克风设备无法使用，请修复后重试",
            3 => "扬声器设备无法使用，请修复后重试",
            4 when active => "当前网络断开，请检查网络后重试",
            5 => "正在通话中，请稍后再试",
            _ => null
        };
        if (detail == null) return;
        phoneWarning = reason is 2 or 3
            ? ShowToast(phoneWarning, "warning", "设备异常", detail, null, null, ("知道了", () => DismissToast(phoneWarning)))
            : ShowToast(phoneWarning, "warning", reason == 5 ? "设备异常" : "电话接力提示", detail, 3, null);
        phoneWarning.PauseOnHover = false;
        phoneWarning.Dismissed = () => phoneWarning = null;
    }
}
