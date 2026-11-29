using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private sealed record ConversationRow(string Id, string Name, bool Online, string Identity, string Snippet,
        DateTimeOffset? Updated, int Unread, bool Draft);
    private sealed record ChatLine(ChatItem Item, bool FirstOfDay);
    private readonly Dictionary<string, string> chatDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> chatReadThrough = new(StringComparer.Ordinal);
    private Dictionary<string, ConversationDigest> conversations = new(StringComparer.Ordinal);
    private readonly ObservableCollection<ChatLine> chatLines = [];
    private readonly TextBox chatSearch = new() { Watermark = "ค้นหาชื่อเครื่องหรือเลขประจำตัว", Height = 42 };
    private readonly TextBlock chatDraftState = new();
    private RadioButton? allConversations, unreadConversations;
    private Button? jumpChat;
    private ScrollViewer? chatScroll;
    private string? chatDevice;
    private bool unreadChatOnly;
    private bool switchingDraft;
    private bool replacingChat;
    private bool sendingChat;
    private bool chatNeedsJump;
    private int chatUnreadBelow;
    private Control chatEmptyRow = null!;

    private void InitializeChat()
    {
        AutomationProperties.SetName(chatSearch, "ค้นหาบทสนทนา");
        ChatList.ItemsSource = chatLines;
        chatSearch.TextChanged += (_, _) => UpdateChatTargets();
        NoticeText.TextChanged += (_, _) =>
        {
            if (switchingDraft || chatDevice is not { } id) return;
            StoreChatDraft(id);
            UpdateChatTargets();
            UpdateChatDraftState();
        };
        ChatList.Loaded += (_, _) => Dispatcher.UIThread.Post(AttachChatScroll, DispatcherPriority.Loaded);
    }

    private void BuildChatContent()
    {
        foreach (var control in new Control[] { ChatTargets, ChatList, NoticeText, chatSearch, chatDraftState })
            if (control.Parent is Panel parent) parent.Children.Remove(control);
        ChatTargets.ItemTemplate = new FuncDataTemplate<ConversationRow>((item, _) => item is null ? null : RenderConversation(item));
        ChatList.ItemTemplate = new FuncDataTemplate<ChatLine>((item, _) => item is null ? null : ChatBubble(item));
        if (ChatList.Styles.Count == 0)
        {
            ChatList.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
            {
                Setters =
                {
                    new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                    new Setter(FocusableProperty, false), new Setter(IsHitTestVisibleProperty, false),
                    new Setter(PaddingProperty, new Thickness(9, 4))
                }
            });
            ChatTargets.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
            {
                Setters = { new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch) }
            });
        }
        allConversations = ChatFilter(false);
        unreadConversations = ChatFilter(true);
        theme.InputIcon(chatSearch, "magnifier");
        var filters = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 4 };
        Put(filters, allConversations, 0);
        Put(filters, unreadConversations, 1);
        var rail = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8 };
        Put(rail, Column(8, Row(8, IconFor("chat-round-dots"), theme.Text("บทสนทนา", 17, bold: true)),
            chatSearch, Box(theme.Soft, filters, 10, new Thickness(3), theme.Line)), 0);
        Put(rail, ChatTargets, 0, 1);
        chatName = theme.Text("", 18, bold: true);
        chatStatus = theme.Text("", 12, theme.Muted);
        var banner = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10,
            Margin = new Thickness(13, 8) };
        Put(banner, Row(8, IconFor("monitor", 21), Column(2, chatName, chatStatus)), 0);
        Put(banner, Button("แจ้งเตือนบนจอ", "bell", () => _ = OpenScreenNotices()), 1);
        chatEmpty = theme.Text("", 15, theme.Muted);
        var empty = Column(8, IconFor("chat-round-line", 26), chatEmpty);
        chatEmptyRow = empty;
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.VerticalAlignment = VerticalAlignment.Center;
        empty.IsHitTestVisible = false;
        jumpChat = theme.Action("", "alt-arrow-down");
        jumpChat.HorizontalAlignment = HorizontalAlignment.Right;
        jumpChat.VerticalAlignment = VerticalAlignment.Bottom;
        jumpChat.Margin = new Thickness(10, 10, 16, 10);
        jumpChat.Click += (_, _) => ScrollChatToEnd();
        var history = new Grid();
        history.Children.Add(ChatList);
        history.Children.Add(empty);
        history.Children.Add(jumpChat);
        var composerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 7 };
        theme.InputIcon(NoticeText, "chat-round-line");
        Put(composerRow, NoticeText, 0);
        chatSend = theme.Action("ส่ง", "round-arrow-right", true);
        chatSend.Height = InputHeight;
        chatSend.Click += OnNotice;
        Put(composerRow, chatSend, 1);
        chatDraftState.FontSize = 12;
        chatDraftState.Foreground = Paint(theme.Muted);
        var composer = Column(4, composerRow, chatDraftState);
        composer.Margin = new Thickness(13, 8, 13, 10);
        var conversation = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Put(conversation, banner, 0);
        var thread = Box(theme.Soft, history, 0, line: theme.Line);
        thread.BorderThickness = new Thickness(0, 1);
        Put(conversation, thread, 0, 1);
        Put(conversation, composer, 0, 2);
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("275,*"), ColumnSpacing = 13 };
        Put(layout, Box(theme.Surface, rail, 15, new Thickness(11), theme.Line), 0);
        Put(layout, Box(theme.Surface, conversation, 15, line: theme.Line), 1);
        chatContent.Child = layout;
        UpdateChatTargets();
        UpdateChatDisplay();
        if (page == "chat" && chatNeedsJump) ScrollChatToEnd();
    }

    private RadioButton ChatFilter(bool unread)
    {
        var button = new RadioButton { IsChecked = unread == unreadChatOnly, HorizontalAlignment = HorizontalAlignment.Stretch,
            GroupName = "ChatFilter" };
        button.Classes.Add("viewer-mode");
        button.IsCheckedChanged += (_, _) =>
        {
            if (button.IsChecked != true) return;
            unreadChatOnly = unread;
            UpdateChatTargets();
        };
        return button;
    }

    private Control RenderConversation(ConversationRow item)
    {
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 6 };
        Put(layout, DeviceMark(item.Online), 0);
        TextBlock Ellipsis(string text, int size, string? color, bool bold = false)
        {
            var label = theme.Text(text, size, color, bold);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            return label;
        }
        Put(layout, Column(2, Ellipsis(item.Name, 14, null, true),
            Ellipsis(item.Snippet, 12, item.Draft ? theme.Warn : theme.Muted)), 1);
        var time = theme.Text(item.Updated is { } updated ? ConversationTime(updated) : "", 11, theme.Muted);
        var info = Column(2, time);
        info.HorizontalAlignment = HorizontalAlignment.Right;
        if (item.Unread > 0)
        {
            var count = Box(theme.Dark ? "#385EC5" : "#3158C9",
                theme.Text(item.Unread > 99 ? "99+" : item.Unread.ToString(), 11, "#FFFFFF", bold: true), 10, new Thickness(4, 1));
            count.HorizontalAlignment = HorizontalAlignment.Right;
            info.Children.Add(count);
            AutomationProperties.SetName(count, $"{item.Unread} ข้อความที่ยังไม่ได้อ่าน");
        }
        Put(layout, info, 2);
        ToolTip.SetTip(layout, $"{item.Name} · {item.Snippet}");
        return layout;
    }

    private static string ConversationTime(DateTimeOffset stamp) => stamp.LocalDateTime.Date == DateTime.Today
        ? stamp.ToLocalTime().ToString("HH:mm") : stamp.ToLocalTime().ToString("dd/MM");

    private Control ChatBubble(ChatLine line)
    {
        var item = line.Item;
        var mine = item.FromAdministrator;
        var speaker = mine ? "ฉัน" : item.Student is { } student ? $"ผู้ใช้ {student}" : "ผู้ใช้";
        var color = mine ? theme.Accent : theme.Muted;
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 14 };
        Put(header, theme.Text(speaker, 12, color, bold: true), 0);
        Put(header, Row(4, Icon("clock-circle", color, 12), theme.Text(item.Occurred.ToLocalTime().ToString("HH:mm"), 11, color)), 1);
        var bubble = Box(mine ? (theme.Dark ? "#273E67" : "#E9EFFF") : theme.Surface,
            Column(2, header, theme.Text(item.Message, 15)), 12, new Thickness(10, 6), theme.Line);
        bubble.MaxWidth = 470;
        var mark = Box(mine ? (theme.Dark ? "#273E67" : "#E9EFFF") : theme.Soft,
            Icon(mine ? "shield-check" : "user-rounded", color, 16), 8, new Thickness(6), theme.Line);
        mark.VerticalAlignment = VerticalAlignment.Bottom;
        var row = mine ? Row(6, bubble, mark) : Row(6, mark, bubble);
        row.HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        if (!line.FirstOfDay) return row;
        var date = item.Occurred.LocalDateTime.Date;
        var divider = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), ColumnSpacing = 9 };
        Border Line() => new() { Background = Paint(theme.Line), Height = 1, VerticalAlignment = VerticalAlignment.Center };
        Put(divider, Line(), 0);
        Put(divider, theme.Text(date == DateTime.Today ? "วันนี้" : date.ToString("d MMM yyyy", ThaiUiCulture), 12, theme.Muted), 1);
        Put(divider, Line(), 2);
        return Column(8, divider, row);
    }

    private void UpdateChatTargets()
    {
        if (allConversations is null || unreadConversations is null) return;
        if (chatDevice is not null && !desks.Any(desk => desk.Id == chatDevice))
            SwitchChat(null);
        var term = chatSearch.Text?.Trim() ?? "";
        var all = desks.Select(desk =>
        {
            var saved = conversations.GetValueOrDefault(desk.Id);
            var msg = saved?.Latest;
            var draft = chatDrafts.GetValueOrDefault(desk.Id);
            var unread = msg is not null && msg.Id > chatReadThrough.GetValueOrDefault(desk.Id)
                ? saved!.Unread : 0;
            if (desk.Id == chatDevice && chatLines.Count > 0)
                unread = Math.Max(chatUnreadBelow, unread);
            return new ConversationRow(desk.Id, desk.Name, desk.Online, desk.StudentLabel(), draft is not null ? $"ฉบับร่าง · {draft}" :
                msg is null ? (desk.Online ? "ยังไม่มีข้อความ" : "ออฟไลน์") :
                (msg.FromAdministrator ? "ฉัน · " : "") + msg.Message, msg?.Occurred, unread, draft is not null);
        }).OrderByDescending(item => item.Updated).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        allConversations.Content = $"ทั้งหมด {all.Length}";
        unreadConversations.Content = $"ยังไม่อ่าน {all.Count(item => item.Unread > 0)}";
        var items = all.Where(item => (!unreadChatOnly || item.Unread > 0) &&
            (item.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || item.Identity.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (ChatTargets.ItemsSource is ConversationRow[] old && old.SequenceEqual(items) &&
            (chatDevice is not null || page != "chat" || items.Length == 0)) { UpdateChatDisplay(); return; }
        refreshingChatTargets = true;
        try
        {
            ChatTargets.ItemsSource = items;
            ChatTargets.SelectedItem = items.FirstOrDefault(item => item.Id == chatDevice);
            if (chatDevice is null && page == "chat")
                ChatTargets.SelectedItem = items.FirstOrDefault(item => item.Id == overviewSelected) ?? items.FirstOrDefault();
        }
        finally { refreshingChatTargets = false; }
        SelectChat();
    }

    private void SelectChat()
    {
        if (ChatTargets.SelectedItem is ConversationRow row && row.Id != chatDevice)
        {
            SwitchChat(row.Id);
            if (page == "chat" && api is { Token: not null } service) _ = RefreshChat(service);
        }
        UpdateChatDisplay();
    }

    private void SwitchChat(string? id)
    {
        if (chatDevice is { } previous) StoreChatDraft(previous);
        chatDevice = id;
        replacingChat = true;
        chatLines.Clear();
        replacingChat = false;
        chatUnreadBelow = 0;
        chatNeedsJump = id is not null;
        switchingDraft = true;
        NoticeText.Text = id is not null ? chatDrafts.GetValueOrDefault(id) ?? "" : "";
        switchingDraft = false;
    }

    private void StoreChatDraft(string id)
    {
        if (string.IsNullOrWhiteSpace(NoticeText.Text)) chatDrafts.Remove(id);
        else chatDrafts[id] = NoticeText.Text;
    }

    private void UpdateChatDisplay()
    {
        if (chatName is null) return;
        var target = desks.FirstOrDefault(item => item.Id == chatDevice);
        chatName.Text = target?.Name ?? "เลือกเครื่องเพื่อดูข้อความ";
        chatStatus.Text = target is null ? "" : $"{(target.Online ? "ออนไลน์" : "ออฟไลน์")} · {target.StudentLabel()}";
        chatStatus.Foreground = Paint(target?.Online == true ? theme.Success : theme.Muted);
        NoticeText.IsEnabled = target is not null;
        chatSend.IsEnabled = target?.Online == true && !sendingChat;
        NoticeText.Watermark = target is { Online: false } ? "เขียนฉบับร่างไว้ได้ เครื่องนี้ออฟไลน์" : "พิมพ์ข้อความ";
        chatEmpty.Text = target is null ? "เลือกเครื่องจากรายการด้านซ้าย" : chatNeedsJump ? "กำลังโหลดข้อความ" : "ยังไม่มีข้อความในบทสนทนา";
        chatEmptyRow.IsVisible = chatLines.Count == 0;
        UpdateChatDraftState();
        if (jumpChat is not null)
        {
            jumpChat.IsVisible = chatUnreadBelow > 0;
            jumpChat.Content = Row(5, Icon("alt-arrow-down", theme.Accent, 16),
                theme.Text($"ข้อความใหม่ {chatUnreadBelow} ข้อความ", 13, theme.Accent, bold: true));
        }
    }

    private void UpdateChatDraftState()
    {
        var hasDraft = chatDevice is { } id && chatDrafts.ContainsKey(id);
        chatDraftState.IsVisible = hasDraft;
        chatDraftState.Text = hasDraft ? $"เก็บฉบับร่างของ {chatDevice!.ToUpperInvariant()} แล้ว" : "";
    }

    private async Task RefreshChat(ClassroomApi service)
    {
        if (refreshingChat || service.Token is not { } token || page != "chat") return;
        refreshingChat = true;
        var device = chatDevice;
        try
        {
            try
            {
                var summary = await service.Post<ConversationDigest[]>("api/teacher/chat/conversations",
                    new Dictionary<string, long>(chatReadThrough), lifetime.Token);
                if (closing || service.Token != token || page != "chat") return;
                conversations = summary.ToDictionary(item => item.Latest.Device, StringComparer.Ordinal);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException) { }
            if (device is not null)
            {
                var msgs = await service.Get<ChatItem[]>($"api/teacher/chat?device={Uri.EscapeDataString(device)}", lifetime.Token);
                if (!closing && service.Token == token && device == chatDevice && page == "chat") UpdateChatMessages(msgs);
            }
            if (!closing && service.Token == token && page == "chat") UpdateChatTargets();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException) { }
        finally
        {
            refreshingChat = false;
            if (!closing && service.Token == token && page == "chat" && device != chatDevice) _ = RefreshChat(service);
        }
    }

    private void UpdateChatMessages(ChatItem[] incoming)
    {
        var follow = chatNeedsJump || NearChatEnd();
        var prior = chatLines.LastOrDefault()?.Item;
        var latestId = prior?.Id ?? 0;
        var next = latestId > 0 ? incoming.Where(item => item.Id > latestId).ToArray() : incoming;
        if (next.Length == 0 && !chatNeedsJump && latestId > 0) return;
        if (latestId == 0 && prior is not null && chatLines.Select(line => line.Item).SequenceEqual(incoming)) return;
        replacingChat = true;
        try
        {
            if (latestId == 0) chatLines.Clear();
            foreach (var item in next)
            {
                var previousDate = chatLines.LastOrDefault()?.Item.Occurred.LocalDateTime.Date;
                chatLines.Add(new(item, previousDate != item.Occurred.LocalDateTime.Date));
            }
            while (chatLines.Count > (follow ? 200 : 500)) chatLines.RemoveAt(0);
        }
        finally { replacingChat = false; }
        chatNeedsJump = false;
        if (follow) ScrollChatToEnd();
        else chatUnreadBelow += next.Count(item => !item.FromAdministrator);
        UpdateChatDisplay();
    }

    private void AttachChatScroll()
    {
        var next = ChatList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (ReferenceEquals(next, chatScroll)) return;
        if (chatScroll is not null) chatScroll.ScrollChanged -= ChatScrolled;
        chatScroll = next;
        if (chatScroll is not null) chatScroll.ScrollChanged += ChatScrolled;
    }

    private bool NearChatEnd() => chatScroll is null || chatScroll.Extent.Height - chatScroll.Viewport.Height - chatScroll.Offset.Y <= 24;

    private void ChatScrolled(object? sender, ScrollChangedEventArgs args)
    {
        if (!replacingChat && page == "chat" && NearChatEnd() && chatUnreadBelow > 0) MarkChatRead();
    }

    private void ScrollChatToEnd()
    {
        var last = chatLines.LastOrDefault();
        if (last is not null && page == "chat")
        {
            var id = chatDevice;
            Dispatcher.UIThread.Post(() =>
            {
                if (page != "chat" || id != chatDevice) return;
                ChatList.ScrollIntoView(last);
                MarkChatRead();
            }, DispatcherPriority.Loaded);
        }
    }

    private void MarkChatRead()
    {
        if (chatDevice is not { } id || chatLines.LastOrDefault() is not { } last) return;
        chatReadThrough[id] = Math.Max(chatReadThrough.GetValueOrDefault(id), last.Item.Id);
        chatUnreadBelow = 0;
        UpdateChatTargets();
    }

    private void ClearChatSession()
    {
        SwitchChat(null);
        chatDrafts.Clear();
        chatReadThrough.Clear();
        conversations.Clear();
        chatSearch.Text = "";
        ChatTargets.ItemsSource = null;
        UpdateChatTargets();
    }
}
