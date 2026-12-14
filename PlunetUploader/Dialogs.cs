namespace PlunetUploader;

sealed class LoginForm : Form
{
    readonly TextBox txtUrl = new() { Dock = DockStyle.Fill };
    readonly TextBox txtUser = new() { Dock = DockStyle.Fill, PlaceholderText = "e-mail / login name" };
    readonly TextBox txtPassword = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    readonly CheckBox chkRemember = new() { Text = "Remember password on this PC (encrypted for your Windows account)", AutoSize = true };
    readonly Settings settings;

    public string Url => txtUrl.Text.Trim();
    public string User => txtUser.Text.Trim();
    public string Password => txtPassword.Text;

    public LoginForm(Settings settings, string error)
    {
        this.settings = settings;
        Text = "Log in to Plunet";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(10);

        var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Width = 520 };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 380));
        if (error != "")
        {
            var e = new Label { Text = error, ForeColor = Color.Firebrick, AutoSize = true, MaximumSize = new Size(500, 0) };
            t.Controls.Add(e, 0, 0);
            t.SetColumnSpan(e, 2);
        }
        AddRow(t, "Plunet address", txtUrl);
        AddRow(t, "User name", txtUser);
        AddRow(t, "Password", txtPassword);
        t.Controls.Add(chkRemember);
        t.SetColumnSpan(chkRemember, 2);
        var ok = new Button { Text = "Log in", DialogResult = DialogResult.None, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([cancel, ok]);
        t.Controls.Add(buttons);
        t.SetColumnSpan(buttons, 2);
        Controls.Add(t);
        AcceptButton = ok;
        CancelButton = cancel;

        txtUrl.Text = settings.Url;
        txtUser.Text = settings.User;
        txtPassword.Text = settings.Password;
        chkRemember.Checked = settings.Remember;
        ok.Click += (_, _) => Accept();
        Shown += (_, _) => (User == "" ? txtUser : txtPassword).Focus();
    }

    static void AddRow(TableLayoutPanel t, string caption, Control c)
    {
        t.Controls.Add(new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 8, 3) });
        t.Controls.Add(c);
    }

    void Accept()
    {
        if (Url == "" || User == "" || Password == "") return;
        settings.Url = Url;
        settings.User = User;
        settings.Remember = chkRemember.Checked;
        settings.Password = chkRemember.Checked ? Password : "";
        settings.Save();
        DialogResult = DialogResult.OK;
    }
}
