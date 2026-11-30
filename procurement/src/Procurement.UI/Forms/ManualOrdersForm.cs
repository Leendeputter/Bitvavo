using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Procurement.Services.Orders;
using Procurement.UI.Support;
using static Procurement.UI.Support.GridFormatting;

namespace Procurement.UI.Forms
{
    /// <summary>
    /// "Handmatig te bestellen" (30 nov 2026, approved outline "Opzet: bestelmethode per leverancier"),
    /// the desktop twin of the web page: POs in MAX that aren't at the supplier yet. Built in code (no
    /// Designer file): a toolbar, one grid and a status line. Logic in ManualOrdersScreenService.
    /// </summary>
    public class ManualOrdersForm : Form
    {
        private readonly ManualOrdersScreenService _screen;
        private readonly DataGridView _grid = new DataGridView();
        private readonly Label _status = new Label();
        private readonly FlowLayoutPanel _toolbar = new FlowLayoutPanel();

        public ManualOrdersForm(ManualOrdersScreenService screen)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));

            Text = "Handmatig te bestellen";
            Size = new Size(1150, 520);
            StartPosition = FormStartPosition.CenterParent;

            _toolbar.Dock = DockStyle.Top;
            _toolbar.Height = 34;
            _toolbar.Padding = new Padding(4);
            AddButton("Refresh", async () => await LoadOrdersAsync());
            AddButton("Uploadbestand...", SaveUploadFileAsync);
            AddButton("Open webshop", OpenWebshop);
            AddButton("Geplaatst...", MarkPlacedAsync);
            AddButton("Annuleren...", CancelAsync);

            _grid.Dock = DockStyle.Fill;
            _grid.ReadOnly = true;
            _grid.AllowUserToAddRows = false;
            _grid.AllowUserToDeleteRows = false;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.MultiSelect = false;
            _grid.AutoGenerateColumns = true;

            _status.Dock = DockStyle.Bottom;
            _status.Height = 22;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _status.BorderStyle = BorderStyle.Fixed3D;

            Controls.Add(_grid);
            Controls.Add(_toolbar);
            Controls.Add(_status);

            ClassicStyle.ApplyClassicStyle(this);
            BackColor = ClassicStyle.ClassicScreenBackColor;
            EnableRowNumberHeaders(_grid);
            if (!_screen.OrderingEnabled)
                _status.Text = "Bestellen staat uit (Ordering.Enabled = false): \"Geplaatst\" schrijft niets naar MAX.";

            Load += async (s, e) => await LoadOrdersAsync();
        }

        private void AddButton(string text, Func<System.Threading.Tasks.Task> action)
        {
            var button = new Button { Text = text, AutoSize = true, Margin = new Padding(2) };
            button.Click += async (s, e) =>
            {
                try { await action(); }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.GetBaseException().Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            _toolbar.Controls.Add(button);
        }

        private void AddButton(string text, Action action) =>
            AddButton(text, () => { action(); return System.Threading.Tasks.Task.CompletedTask; });

        private async System.Threading.Tasks.Task LoadOrdersAsync()
        {
            var rows = await _screen.GetOrdersAsync();
            _grid.DataSource = rows.ToList();
            if (_grid.Columns["Id"] != null) _grid.Columns["Id"].Visible = false;
            if (_grid.Columns["WebshopUrl"] != null) _grid.Columns["WebshopUrl"].Visible = false;
            if (_grid.Columns["OrderMethod"] != null) _grid.Columns["OrderMethod"].HeaderText = "Bestelmethode";
            if (_grid.Columns["Note"] != null)
            {
                _grid.Columns["Note"].HeaderText = "Wat te doen";
                _grid.Columns["Note"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            }
            if (_grid.Columns["OrderTotal"] != null) _grid.Columns["OrderTotal"].DefaultCellStyle.Format = "N2";
            foreach (DataGridViewRow row in _grid.Rows)
                if (row.DataBoundItem is ManualOrderRow r && r.Note != null && r.Note.Contains("mislukt"))
                    row.DefaultCellStyle.BackColor = Color.FromArgb(255, 235, 205);
            _status.Text = $"{rows.Count} order(s) handmatig te bestellen.";
        }

        private ManualOrderRow Current()
        {
            var row = _grid.CurrentRow?.DataBoundItem as ManualOrderRow;
            if (row == null)
                MessageBox.Show(this, "Selecteer eerst een order.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return row;
        }

        private async System.Threading.Tasks.Task SaveUploadFileAsync()
        {
            var row = Current();
            if (row == null) return;
            var file = await _screen.GetUploadFileAsync(row.Id);
            using (var dialog = new SaveFileDialog { FileName = file.FileName, Filter = "CSV (*.csv)|*.csv|Alle bestanden|*.*" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                File.WriteAllText(dialog.FileName, file.Content, new UTF8Encoding(false));
                _status.Text = $"Uploadbestand opgeslagen: {dialog.FileName}";
            }
        }

        private void OpenWebshop()
        {
            var row = Current();
            if (row == null) return;
            if (string.IsNullOrWhiteSpace(row.WebshopUrl))
            {
                MessageBox.Show(this, $"Geen webshop-URL voor {row.Supplier}; vul die in bij Settings > Suppliers (OrderWebshopUrl).",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Process.Start(new ProcessStartInfo(row.WebshopUrl) { UseShellExecute = true });
        }

        private async System.Threading.Tasks.Task MarkPlacedAsync()
        {
            var row = Current();
            if (row == null) return;

            using (var dialog = new Form
            {
                Text = "Geplaatst",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
                ClientSize = new Size(460, 170)
            })
            {
                var info = new Label
                {
                    Text = $"{row.Supplier} {row.ErpPoNumber}: het ordernummer gaat naar MAX (CONFRM_16). Met een bevestigde leverdatum telt de order als bevestigd.",
                    Location = new Point(12, 10), Size = new Size(436, 34)
                };
                var numberLabel = new Label { Text = "Ordernummer leverancier", Location = new Point(12, 56), AutoSize = true };
                var number = new TextBox { Location = new Point(180, 53), Width = 268, MaxLength = 15 };
                var dateCheck = new CheckBox { Text = "Bevestigde leverdatum", Location = new Point(12, 88), AutoSize = true };
                var date = new DateTimePicker { Location = new Point(180, 85), Width = 150, Format = DateTimePickerFormat.Short, Enabled = false };
                dateCheck.CheckedChanged += (s, e) => date.Enabled = dateCheck.Checked;
                var ok = new Button { Text = "Opslaan", DialogResult = DialogResult.OK, Location = new Point(292, 130) };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(373, 130) };
                dialog.Controls.AddRange(new Control[] { info, numberLabel, number, dateCheck, date, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                ClassicStyle.ApplyClassicStyle(dialog);

                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                if (string.IsNullOrWhiteSpace(number.Text))
                {
                    MessageBox.Show(this, "Vul het ordernummer van de leverancier in.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                await _screen.MarkPlacedAsync(row.Id, number.Text.Trim(), dateCheck.Checked ? date.Value.Date : (DateTime?)null);
            }
            await LoadOrdersAsync();
            _status.Text = $"{row.ErpPoNumber} geplaatst; het ordernummer staat in MAX.";
        }

        private async System.Threading.Tasks.Task CancelAsync()
        {
            var row = Current();
            if (row == null) return;
            var answer = MessageBox.Show(this,
                $"{row.Supplier} {row.ErpPoNumber} wordt niet besteld en verdwijnt van deze lijst.\n\nDe inkooporder blijft in MAX staan; verwijder hem daar zelf als hij niet nodig is.",
                "Annuleren", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return;
            await _screen.CancelAsync(row.Id);
            await LoadOrdersAsync();
            _status.Text = $"{row.ErpPoNumber} geannuleerd.";
        }
    }
}
