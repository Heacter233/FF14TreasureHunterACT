// ConsentForm.cs
using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace FF14TreasureHunterACT
{
    /// <summary>
    /// 贡献挖宝数据的授权窗口。
    /// 首次点击「贡献挖宝数据并上传」时弹出，如实说明采集内容与用途。
    /// </summary>
    public class ConsentForm : Form
    {
        public const string DataSiteUrl = "https://heikadi.top/FF14ds/WBKJ/deep/";

        private TextBox _txtNick;
        private CheckBox _chkAgree;

        /// <summary>用户填写的昵称（同意后使用）</summary>
        public string Nickname
        {
            get
            {
                string s = (_txtNick != null ? _txtNick.Text : "").Trim();
                return string.IsNullOrEmpty(s) ? "匿名" : s;
            }
        }

        public ConsentForm(string currentNickname)
        {
            Text = "贡献挖宝数据 · 请先阅读";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(640, 560);
            BackColor = Color.FromArgb(250, 250, 250);
            Font = new Font("Microsoft YaHei", 9F);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                Padding = new Padding(16)
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 正文
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 昵称
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));   // 勾选
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // 按钮

            // ---------- 正文 ----------
            var txt = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                BackColor = Color.FromArgb(250, 250, 250),
                Height = 360,
                ScrollBars = RichTextBoxScrollBars.Vertical,
                DetectUrls = false
            };
            txt.Rtf = BuildRtf();
            root.Controls.Add(txt, 0, 0);

            // ---------- 昵称 ----------
            var nickPanel = new Panel { Dock = DockStyle.Fill, Height = 46, Padding = new Padding(0, 10, 0, 8) };
            var lblNick = new Label { Text = "贡献者昵称：", Dock = DockStyle.Left, Width = 92, TextAlign = ContentAlignment.MiddleLeft };
            _txtNick = new TextBox
            {
                Dock = DockStyle.Left,
                Width = 200,
                Text = string.IsNullOrWhiteSpace(currentNickname) ? "" : currentNickname
            };
            var lblNickHint = new Label
            {
                Text = "留空则显示为「匿名」",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(128, 128, 128),
                Padding = new Padding(8, 0, 0, 0)
            };
            nickPanel.Controls.Add(lblNickHint);
            nickPanel.Controls.Add(_txtNick);
            nickPanel.Controls.Add(lblNick);
            root.Controls.Add(nickPanel, 0, 1);

            // ---------- 网站链接 + 同意勾选 ----------
            var mid = new Panel { Dock = DockStyle.Fill, Height = 62, Padding = new Padding(0, 4, 0, 4) };

            var lnk = new LinkLabel
            {
                Text = "查看数据网站（这里能看到贡献的统计结果）",
                Dock = DockStyle.Top,
                Height = 22,
                LinkColor = Color.FromArgb(0, 102, 204)
            };
            lnk.LinkClicked += (s, e) =>
            {
                try { Process.Start(DataSiteUrl); }
                catch (Exception ex) { MessageBox.Show("打开浏览器失败：" + ex.Message); }
            };

            _chkAgree = new CheckBox
            {
                Text = "我已阅读以上说明，同意贡献上述数据（不含任何隐私信息）",
                Dock = DockStyle.Top,
                Height = 30,
                Checked = false
            };

            mid.Controls.Add(_chkAgree);
            mid.Controls.Add(lnk);
            root.Controls.Add(mid, 0, 2);

            // ---------- 按钮 ----------
            var btnPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(0, 12, 0, 0)
            };
            var btnAgree = new Button { Text = "同意", Width = 110, Height = 32, DialogResult = DialogResult.None };
            var btnReject = new Button { Text = "拒绝", Width = 110, Height = 32, DialogResult = DialogResult.Cancel };

            btnAgree.Click += (s, e) =>
            {
                if (!_chkAgree.Checked)
                {
                    MessageBox.Show(this, "请先勾选下方的同意项。", "提示",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };

            btnPanel.Controls.Add(btnReject);
            btnPanel.Controls.Add(btnAgree);
            root.Controls.Add(btnPanel, 0, 3);

            Controls.Add(root);
            AcceptButton = btnAgree;
            CancelButton = btnReject;
        }

        /// <summary>用 RTF 排版正文，避免中英文混排时行距难看</summary>
        private static string BuildRtf()
        {
            string body =
                "\\pard\\sb0\\sa8\\f0\\fs20 " +
                "开启后，插件会在你挖宝时记录以下数据，并在每趟结束后上传到统计服务器。\\par " +
                "\\pard\\sb0\\sa4\\f0\\fs20\\b 会采集的内容：\\b0\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 宝物库每层的怪物名、特殊怪名\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 该层获得的战利品物品名\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 选择的门（左/中/右）、是否成功、是否发光保送\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 进入的区域名（如「运河宝物库深层」）与时间\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 你填写的贡献者昵称（默认匿名）\\par " +
                "\\pard\\sb10\\sa4\\f0\\fs20\\b 绝对不会采集：\\b0\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 角色名、服务器、账号信息\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 聊天内容、队伍成员、好友关系\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 金币、位置坐标、背包、仓库\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 任何可用来识别你本人的信息\\par " +
                "\\pard\\sb10\\sa4\\f0\\fs20\\b 用途说明：\\b0\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 仅用于统计「哪层选哪个门更容易成功」，结果公开在数据网站\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · \\b 采集的数据不做任何商业用途\\b0，不出售、不提供给第三方\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 上传内容匿名汇总，网站只展示统计结果，不展示个人记录\\par " +
                "\\pard\\sb10\\sa4\\f0\\fs20 如果不同意，直接点「拒绝」即可，插件功能不受任何影响。\\par " +
                "\\pard\\sb0\\sa2\\f0\\fs20 你随时可以在主界面取消勾选，立即停止采集与上传。\\par " +
                "\\pard\\sb10\\sa4\\f0\\fs20\\b 关于记忆：\\b0\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 你的选择与昵称会写入本机配置文件（settings.json，另存一份 vault_consent.json），\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20   插件更新、ACT 更新或重装插件后都会自动恢复，不需要重新勾选/填写\\par " +
                "\\pard\\li240\\sb0\\sa2\\f0\\fs20 · 想反悔：取消勾选即停止采集；也可以直接删掉上面两个文件，等于重置为「未授权」\\par";

            return @"{\rtf1\ansi\ansicpg936\deff0{\fonttbl{\f0\fnil\fcharset134 Microsoft YaHei;}}" + body + "}";
        }
    }
}
