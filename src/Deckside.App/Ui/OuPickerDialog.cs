using System.Runtime.Versioning;
using Deckside.Core.Directory;
using Deckside.Directory;
using static Deckside.App.Ui.Text;

namespace Deckside.App.Ui;

/// <summary>Tree of the OUs under a base OU with check boxes, to choose the ones left out of the reports.</summary>
[SupportedOSPlatform("windows")]
internal static class OuPickerDialog
{
    /// <summary>Returns the chosen OUs (only the top-most ones: a checked OU already covers its children), or null if cancelled.</summary>
    public static IReadOnlyList<string>? Choose(IWin32Window owner, IDirectory directory, string baseOu, IReadOnlyList<string> current)
    {
        using var f = new Form
        {
            AutoScaleDimensions = new SizeF(96F, 96F),
            AutoScaleMode = AutoScaleMode.Dpi,
            Text = S("OUs excluded from the reports"),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.Sizable,
            MinimizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(640, 560),
            MinimumSize = new Size(480, 400),
            BackColor = Theme.Surface,
            Font = Theme.Body,
        };
        var tree = new TreeView { Dock = DockStyle.Fill, CheckBoxes = true, BorderStyle = BorderStyle.None, Font = Theme.Body, HideSelection = false, ItemHeight = 24 };
        var note = Make.Note(F("Check the OUs to leave out, with everything below them. Base: {0}", baseOu));
        note.Dock = DockStyle.Top;
        var status = Make.Note(S("Reading the OUs..."));
        status.Dock = DockStyle.Bottom;
        var middle = new Panel { Dock = DockStyle.Fill, Padding = new Padding(18, 12, 18, 6) };
        var frame = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Border, Padding = new Padding(1) };
        frame.Controls.Add(tree);
        middle.Controls.Add(frame);
        middle.Controls.Add(status);
        middle.Controls.Add(note);
        var ok = Make.Primary(S("Accept"));
        ok.DialogResult = DialogResult.OK;
        ok.Enabled = false;
        var cancel = Make.Secondary(S("Cancel"));
        cancel.DialogResult = DialogResult.Cancel;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(16, 10, 16, 10), BackColor = Theme.Background };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        f.Controls.Add(middle);
        f.Controls.Add(buttons);
        f.AcceptButton = ok;
        f.CancelButton = cancel;

        f.Shown += async (_, _) =>
        {
            try
            {
                var ous = await Task.Run(() => directory.Search(baseOu, "(objectClass=organizationalUnit)", SearchDepth.Subtree, ["ou", "description"]));
                if (f.IsDisposed)
                {
                    return;
                }

                Fill(tree, baseOu, ous, current);
                status.Text = F("{0} OUs.", ous.Count);
                ok.Enabled = true;
            }
            catch (DirectoryException ex)
            {
                if (!f.IsDisposed)
                {
                    status.ForeColor = Theme.Danger;
                    status.Text = Messages.ForCode(ex.Code) + " " + ex.Detail;
                }
            }
        };

        if (f.ShowDialog(owner) != DialogResult.OK)
        {
            return null;
        }

        var chosen = new List<string>();
        Collect(tree.Nodes, chosen);
        return chosen;
    }

    private static void Fill(TreeView tree, string baseOu, IReadOnlyList<DirectoryObject> ous, IReadOnlyList<string> current)
    {
        tree.BeginUpdate();
        var nodes = new Dictionary<string, TreeNode>(StringComparer.OrdinalIgnoreCase);
        var root = new TreeNode(DistinguishedName.FirstRdn(baseOu).Value) { Tag = DistinguishedName.Normalize(baseOu), ToolTipText = baseOu };
        nodes[(string)root.Tag] = root;
        tree.Nodes.Add(root);
        foreach (var ou in ous.OrderBy(o => DistinguishedName.Parse(o.Dn).Count))
        {
            if (nodes.ContainsKey(ou.Dn))
            {
                continue; // the base OU itself
            }

            var node = new TreeNode(DistinguishedName.FirstRdn(ou.Dn).Value) { Tag = ou.Dn, ToolTipText = ou.Dn };
            node.Checked = current.Any(c => DistinguishedName.AreEqual(c, ou.Dn));
            (nodes.TryGetValue(ou.ParentDn, out var parent) ? parent.Nodes : root.Nodes).Add(node);
            nodes[ou.Dn] = node;
        }

        Sort(root.Nodes);
        root.Expand();
        foreach (var node in nodes.Values.Where(n => n.Checked))
        {
            node.EnsureVisible();
        }

        tree.EndUpdate();
    }

    private static void Sort(TreeNodeCollection nodes)
    {
        var sorted = nodes.Cast<TreeNode>().OrderBy(n => n.Text, StringComparer.OrdinalIgnoreCase).ToList();
        nodes.Clear();
        foreach (var n in sorted)
        {
            Sort(n.Nodes);
            nodes.Add(n);
        }
    }

    private static void Collect(TreeNodeCollection nodes, List<string> chosen)
    {
        foreach (TreeNode n in nodes)
        {
            if (n.Checked && n.Level > 0)
            {
                chosen.Add((string)n.Tag!);
                continue; // its children are already covered
            }

            Collect(n.Nodes, chosen);
        }
    }
}
