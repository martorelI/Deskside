using System.Diagnostics;
using System.Runtime.Versioning;
using Deckside.App.Ui;
using Deckside.Core.Reports;
using Deckside.Operations;
using Deckside.Reports;
using static Deckside.App.Ui.Text;

namespace Deckside.App.Pages;

/// <summary>
/// Domain hygiene report (the PowerShell report, extended): disabled objects, expired and expiring passwords,
/// inactivity, lockouts, password exceptions, account expiry and unsupported systems. Read only. Base OU,
/// excluded OUs and thresholds come from Settings. Export to Excel and CSV in the Reports folder.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ReportsPage : Page
{
    private readonly Tabs tabs = new();
    private readonly Label scopeText = Make.Note("");
    private readonly Banner banner = new();
    private readonly Panel empty = new() { Dock = DockStyle.Fill, BackColor = Theme.Background, Padding = new Padding(24, 16, 24, 16) };
    private readonly Button run;
    private readonly Button excel;
    private readonly Button csv;
    private DomainReport? report;

    public ReportsPage(MainForm shell)
        : base(shell, S("Reports"), S("Domain hygiene: disabled objects, expired passwords, inactivity, lockouts and more. Read only."))
    {
        var scopeBar = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = Theme.Surface, Padding = new Padding(24, 10, 24, 0) };
        scopeText.Dock = DockStyle.Fill;
        scopeText.AutoSize = false;
        scopeText.AutoEllipsis = true;
        scopeBar.Controls.Add(scopeText);
        var scopeLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Border };

        var hint = new Card(S("No report yet"), S("Press \"Run report\". Base OU, excluded OUs and thresholds are set in Settings."));
        empty.Controls.Add(hint);

        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(tabs);
        body.Controls.Add(empty);
        body.Controls.Add(banner);
        body.Controls.Add(scopeLine);
        body.Controls.Add(scopeBar);
        tabs.Visible = false;
        SetBody(body);

        Action(Make.Secondary(S("Open folder"), (_, _) => OpenFolder()));
        csv = Action(Make.Secondary(S("Export CSV"), async (_, _) => await ExportAsync(excelFormat: false)));
        excel = Action(Make.Secondary(S("Export to Excel"), async (_, _) => await ExportAsync(excelFormat: true)));
        run = Action(Make.Primary(S("Run report"), async (_, _) => await RunAsync()));
        UpdateButtons();
    }

    public override void Activated()
    {
        var scope = ReportScope.From(App.Settings);
        var excluded = scope.ExcludedOus.Count == 0 ? S("none") : string.Join("  ·  ", scope.ExcludedOus.Select(d => Deckside.Core.Directory.DistinguishedName.FirstRdn(d).Value));
        scopeText.Text = scope.IsConfigured
            ? F("Base OU: {0}     Excluded: {1}", scope.BaseOu, excluded)
            : S("No base OU: set the master OU or the report base OU in Settings.");
        UpdateButtons();
    }

    protected override void UpdateButtons()
    {
        run.Enabled = !Shell.Busy && ReportScope.From(App.Settings).IsConfigured;
        excel.Enabled = csv.Enabled = !Shell.Busy && report is not null;
    }

    private async Task RunAsync()
    {
        var settings = App.Settings;
        var directory = App.Directory;
        var t = Tr;
        void Status(string s)
        {
            if (!IsDisposed)
            {
                BeginInvoke(() => Shell.SetStatus(s));
            }
        }

        var result = await Shell.RunAsync(S("Running the report..."), token => DomainReportOperation.Run(directory, settings, Deckside.Core.Time.SystemClock.Instance, t, Status, token));
        if (result is null || IsDisposed)
        {
            return;
        }

        report = result;
        Show(result);
        var problems = result.Tables.Sum(x => x.Count);
        banner.Show(null, Theme.Muted, Theme.Background);
        Shell.SetStatus(F("Report ready: {0} users and {1} computers read, {2} findings, {3} objects excluded.", result.UsersRead, result.ComputersRead, problems, result.ExcludedObjects));
        UpdateButtons();
    }

    private void Show(DomainReport r)
    {
        SuspendLayout();
        tabs.Clear();
        tabs.Add(S("Summary"), Summary(r));
        foreach (var table in r.Tables)
        {
            tabs.Add(table.Title + "  (" + table.Count.ToString(Culture) + ")", new ReportTableView(table));
        }

        tabs.Select(0);
        empty.Visible = false;
        tabs.Visible = true;
        ResumeLayout(true);
    }

    private Control Summary(DomainReport r)
    {
        var list = new CardList();
        var tiles = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0), Dock = DockStyle.Top, MaximumSize = new Size(1100, 0) };
        for (var i = 0; i < r.Tables.Count; i++)
        {
            var index = i + 1;
            tiles.Controls.Add(Tile(r.Tables[i], () => tabs.Select(index)));
        }

        var counts = list.Add(new Card(S("Findings"), S("Click a tile to see its table.")));
        tiles.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        counts.Add(tiles);

        var info = list.Add(new Card(S("Report")));
        var fields = new Fields(200);
        fields.Add(S("Generated"), Make.Label(r.GeneratedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", Culture)));
        fields.Add(S("Server"), Make.Label(r.Server));
        fields.Add(S("Operator"), Make.Label(r.Operator.Length > 0 ? r.Operator : S("my Windows session")));
        fields.Add(S("Base OU"), Make.Label(r.BaseOu));
        fields.Add(S("Excluded OUs"), Make.Label(r.ExcludedOus.Count == 0 ? S("none") : string.Join(Environment.NewLine, r.ExcludedOus)));
        fields.Add(S("Read"), Make.Label(F("{0} users, {1} computers ({2} more left out by the excluded OUs)", r.UsersRead, r.ComputersRead, r.ExcludedObjects)));
        info.Add(fields);
        return list;
    }

    private static Control Tile(ReportTable table, Action open)
    {
        var color = table.Count == 0 ? Theme.Success : table.Code is ReportCodes.Disabled or ReportCodes.PasswordExpiring ? Theme.WarningColor : Theme.Danger;
        var tile = new Panel { Size = new Size(240, 96), BackColor = Theme.Surface, Margin = new Padding(0, 0, 12, 12), Cursor = Cursors.Hand, Padding = new Padding(14, 10, 10, 8) };
        var number = new Label { Text = table.Count.ToString(Culture), Font = new Font("Segoe UI Semibold", 22f), ForeColor = color, Dock = DockStyle.Top, Height = 42 };
        var title = new Label { Text = table.Title, Font = Theme.Small, ForeColor = Theme.TextColor, Dock = DockStyle.Fill, AutoEllipsis = true };
        tile.Controls.Add(title);
        tile.Controls.Add(number);
        tile.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawRectangle(pen, 0, 0, tile.Width - 1, tile.Height - 1);
            using var bar = new SolidBrush(color);
            e.Graphics.FillRectangle(bar, 0, 0, 4, tile.Height);
        };
        foreach (Control c in new Control[] { tile, number, title })
        {
            c.Click += (_, _) => open();
        }

        return tile;
    }

    private async Task ExportAsync(bool excelFormat)
    {
        if (report is null)
        {
            return;
        }

        var r = report;
        var t = Tr;
        var folder = App.Paths.Reports;
        var target = Path.Combine(folder, ReportExport.BaseName(r) + (excelFormat ? ".xlsx" : "_csv"));
        var done = await Shell.RunAsync(S("Exporting..."), _ =>
        {
            System.IO.Directory.CreateDirectory(folder);
            if (excelFormat)
            {
                ReportExport.WriteExcel(r, target, t);
            }
            else
            {
                ReportExport.WriteCsv(r, target, t);
            }

            return true;
        });
        if (!done)
        {
            return;
        }

        banner.Show("✓  " + F("Saved in {0}", target), Theme.Success, Theme.SuccessSoft);
        Shell.SetStatus(F("Saved in {0}", target));
        Open(target);
    }

    private void OpenFolder()
    {
        System.IO.Directory.CreateDirectory(App.Paths.Reports);
        Open(App.Paths.Reports);
    }

    private void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Dialogs.Error(FindForm(), ex.Message);
        }
    }
}

/// <summary>One table of the report: description, quick filter and a sortable grid.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ReportTableView : Panel
{
    private readonly ReportTable table;
    private readonly DataGridView grid = Make.Grid();
    private readonly TextBox filter = Make.Input(width: 320);
    private readonly Label count = Make.Note("");

    public ReportTableView(ReportTable table)
    {
        this.table = table;
        Dock = DockStyle.Fill;
        BackColor = Theme.Background;
        Padding = new Padding(24, 8, 24, 16);
        filter.PlaceholderText = S("Filter...");
        filter.TextChanged += (_, _) => Fill();

        foreach (var column in table.Columns)
        {
            var c = new DataGridViewTextBoxColumn { Name = column.Key, HeaderText = column.Title, SortMode = DataGridViewColumnSortMode.Automatic };
            switch (column.Kind)
            {
                case ColumnKind.DateTime:
                    c.DefaultCellStyle.Format = "yyyy-MM-dd HH:mm";
                    c.FillWeight = 70;
                    break;
                case ColumnKind.Date:
                    c.DefaultCellStyle.Format = "yyyy-MM-dd";
                    c.FillWeight = 55;
                    break;
                case ColumnKind.Number:
                    c.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                    c.FillWeight = 45;
                    break;
                case ColumnKind.YesNo:
                    c.FillWeight = 40;
                    break;
                default:
                    c.FillWeight = column.Key is "location" or "description" ? 140 : 80;
                    break;
            }

            grid.Columns.Add(c);
        }

        grid.CellFormatting += (_, e) =>
        {
            if (e.Value is bool b)
            {
                e.Value = b ? Tr.T("Yes") : Tr.T("No");
                e.FormattingApplied = true;
            }
        };
        // Typed values (dates, numbers) sort as such; empty cells go last.
        grid.SortCompare += (_, e) =>
        {
            e.SortResult = e.CellValue1 is null ? (e.CellValue2 is null ? 0 : 1)
                : e.CellValue2 is null ? -1
                : System.Collections.Comparer.DefaultInvariant.Compare(e.CellValue1, e.CellValue2);
            e.Handled = true;
        };

        var description = Make.Note(table.Description);
        description.Dock = DockStyle.Top;
        var top = new Panel { Dock = DockStyle.Top, Height = 40 };
        var row = Make.Row(filter, count);
        count.Margin = new Padding(12, 8, 0, 0);
        row.Dock = DockStyle.Fill;
        top.Controls.Add(row);
        var frame = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Border, Padding = new Padding(1) };
        frame.Controls.Add(grid);
        Controls.Add(frame);
        Controls.Add(top);
        Controls.Add(description);
        Fill();
    }

    private void Fill()
    {
        var text = filter.Text.Trim();
        grid.SuspendLayout();
        grid.Rows.Clear();
        var shown = 0;
        foreach (var r in table.Rows)
        {
            object[] values = [.. r.Select(v => v is DateTimeOffset d ? d.ToLocalTime().DateTime : v!)];
            if (text.Length > 0 && !r.Select((v, i) => ReportExport.Text(v, table.Columns[i].Kind, Tr)).Any(s => s.Contains(text, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            grid.Rows.Add(values);
            shown++;
        }

        grid.ResumeLayout();
        count.Text = text.Length == 0 ? F("{0} rows", table.Count) : F("{0} of {1} rows", shown, table.Count);
    }
}
