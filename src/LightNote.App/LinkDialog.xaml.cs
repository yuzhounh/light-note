using System.Windows;

namespace LightNote.App;

public partial class LinkDialog : Window
{
    public LinkDialog(bool editing, string address, string selectedText)
    {
        InitializeComponent();
        Title = editing ? "编辑链接" : "添加链接";
        AddressBox.Text = address;
        LabelBox.Text = selectedText;
        LabelBox.IsReadOnly = editing || selectedText.Length > 0;
        if (LabelBox.IsReadOnly) HintText.Text = "保留原有显示文字和格式，只设置链接地址。";
        SourceInitialized += (_, _) => WindowNativeHelper.ApplyNativeFrame(this);
        Activated += (_, _) => WindowNativeHelper.ApplyNativeFrame(this);
        Loaded += (_, _) => { WindowNativeHelper.ApplyNativeFrame(this); AddressBox.Focus(); AddressBox.SelectAll(); };
    }

    public string Address { get; private set; } = "";
    public string DisplayText => LabelBox.Text.Trim();

    internal static string? NormalizeAddress(string value)
    {
        var address = value.Trim();
        if (address.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) address = "https://" + address;
        else if (!address.Contains(':') && address.Contains('@')) address = "mailto:" + address;
        if (address.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is "http" or "https") return string.IsNullOrEmpty(uri.Host) ? null : address;
        if (uri.Scheme == "mailto")
        {
            var mailbox = address[7..].Split('?')[0];
            var at = mailbox.IndexOf('@');
            if (at > 0 && at == mailbox.LastIndexOf('@') && mailbox[(at + 1)..].Contains('.') &&
                !mailbox.EndsWith('.')) return address;
        }
        return null;
    }

    private void OnAcceptClick(object sender, RoutedEventArgs e)
    {
        var address = NormalizeAddress(AddressBox.Text);
        if (address is null)
        {
            ErrorText.Text = "请输入有效的 http、https 网页地址或邮箱地址。";
            ErrorText.Visibility = Visibility.Visible;
            AddressBox.Focus();
            return;
        }
        Address = address;
        DialogResult = true;
    }
}
