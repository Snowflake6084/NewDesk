using System;
using System.Collections.Generic;
using System.Globalization;

namespace NewDesk
{
    /// <summary>界面文字：中文 / English / 日本語</summary>
    static class T
    {
        public static readonly string[] Codes = { "zh", "en", "ja" };
        public static readonly string[] NativeNames = { "中文", "English", "日本語" };

        static int cur = 0;
        static readonly Dictionary<string, string[]> map = new Dictionary<string, string[]>();

        static void A(string key, string zh, string en, string ja) { map[key] = new string[] { zh, en, ja }; }

        static T()
        {
            // 格子
            A("rename", "重命名", "Rename", "名前の変更");
            A("toIcon", "切换为图标模式", "Switch to icon view", "アイコン表示に切り替え");
            A("toList", "切换为列表模式", "Switch to list view", "リスト表示に切り替え");
            A("lock", "锁定位置", "Lock position", "位置をロック");
            A("unlock", "解锁位置", "Unlock position", "ロック解除");
            A("expand", "展开", "Expand", "展開");
            A("collapse", "折叠", "Collapse", "折りたたむ");
            A("sortName", "按名称排序", "Sort by name", "名前順に並べ替え");
            A("cleanMissing", "清理已不存在的项目", "Remove missing items", "存在しない項目を削除");
            A("newFence", "新建格子", "New fence", "新しいボックス");
            A("deleteFence", "删除这个格子（文件放回桌面）", "Delete this fence (items go back to desktop)", "このボックスを削除（ファイルはデスクトップに戻る）");
            A("opacity", "调整透明度...", "Adjust transparency...", "透明度の調整...");
            A("dropHint", "把桌面文件拖到这里", "Drag desktop files here", "デスクトップのファイルをここにドラッグ");
            A("missing", "（已不存在）", " (missing)", "（見つかりません）");
            A("defaultFirst", "我的格子", "My fence", "マイボックス");
            A("defaultNew", "新格子", "New fence", "新しいボックス");
            // 项目
            A("open", "打开", "Open", "開く");
            A("openLocation", "打开所在位置", "Open file location", "ファイルの場所を開く");
            A("removeItem", "移出格子（放回桌面显示）", "Remove from fence (show on desktop)", "ボックスから外す（デスクトップに戻す）");
            // 对话框
            A("namePrompt", "格子名称：", "Fence name:", "ボックス名：");
            A("ok", "确定", "OK", "OK");
            A("cancel", "取消", "Cancel", "キャンセル");
            A("fileMissing", "文件已不存在：", "File no longer exists:", "ファイルが見つかりません：");
            A("openFailed", "打开失败：", "Failed to open: ", "開けませんでした：");
            A("deleteAsk", "删除格子「{0}」？", "Delete fence \"{0}\"?", "ボックス「{0}」を削除しますか？");
            A("deleteAskItems", "删除格子「{0}」？\n里面的 {1} 个项目会放回桌面显示（文件本身不会删除）。",
                "Delete fence \"{0}\"?\nIts {1} item(s) will be shown on the desktop again (files are not deleted).",
                "ボックス「{0}」を削除しますか？\n中の {1} 個の項目はデスクトップに戻ります（ファイル自体は削除されません）。");
            A("alreadyRunning", "NewDesk 已经在运行了（右下角托盘里有蓝色方格图标）。",
                "NewDesk is already running (blue grid icon in the system tray).",
                "NewDesk は既に実行中です（タスクトレイの青いアイコン）。");
            A("autostartFailed", "设置开机启动失败：", "Failed to set auto start: ", "自動起動の設定に失敗しました：");
            A("opacityTitle", "调整透明度", "Transparency", "透明度の調整");
            A("bgOpacity", "背景不透明度", "Background opacity", "背景の不透明度");
            A("allOpacity", "整体不透明度（含图标和文字）", "Overall opacity (icons and text too)", "全体の不透明度（アイコンと文字を含む）");
            // 托盘
            A("trayTip", "NewDesk 桌面格子", "NewDesk desktop fences", "NewDesk デスクトップ整理");
            A("lockAll", "全部锁定", "Lock all", "すべてロック");
            A("unlockAll", "全部解锁", "Unlock all", "すべてロック解除");
            A("hideOriginals", "收纳后隐藏桌面上的原图标", "Hide original desktop icons of stored items", "収納したらデスクトップの元アイコンを隠す");
            A("autostart", "开机自动启动", "Start with Windows", "Windows 起動時に自動実行");
            A("language", "语言 / Language", "Language / 语言", "言語 / Language");
            A("hideTray", "隐藏托盘图标", "Hide tray icon", "トレイアイコンを隠す");
            A("trayHiddenInfo", "托盘图标已隐藏。\n\n以后打开设置：点格子标题栏右上角的齿轮按钮。\n想恢复托盘图标：再双击运行一次 NewDesk.exe，或在设置里取消勾选。",
                "The tray icon is now hidden.\n\nTo open settings later, click the gear button at the top right of any fence.\nTo bring the tray icon back, run NewDesk.exe again, or uncheck this option in settings.",
                "トレイアイコンを非表示にしました。\n\n設定はボックスのタイトルバー右上の歯車ボタンから開けます。\nトレイアイコンを戻すには NewDesk.exe をもう一度実行するか、設定でチェックを外してください。");
            A("trayRestored", "NewDesk 正在运行，托盘图标已恢复", "NewDesk is running. Tray icon restored.", "NewDesk は実行中です。トレイアイコンを再表示しました。");
            A("selfReleased", "已把 NewDesk 程序放回桌面：程序本身放在格子里会导致开机无法自动启动。",
                "NewDesk was moved back to the desktop: storing the program itself in a fence breaks auto start.",
                "NewDesk をデスクトップに戻しました：本体をボックスに入れると自動起動できなくなります。");
            A("renameFile", "重命名", "Rename", "名前の変更");
            A("renamePrompt", "新文件名：", "New file name:", "新しいファイル名：");
            A("renameBadName", "文件名不能包含下列字符：\\ / : * ? \" < > |", "A file name can't contain any of these characters: \\ / : * ? \" < > |", "ファイル名に次の文字は使えません：\\ / : * ? \" < > |");
            A("renameExists", "已经有同名的文件了。", "A file with that name already exists.", "同じ名前のファイルが既にあります。");
            A("renameFailed", "重命名失败：", "Rename failed: ", "名前を変更できませんでした：");
            A("undoLastMove", "撤销上次文件移动...", "Undo last file move...", "直前のファイル移動を元に戻す...");
            A("fileMoveHistory", "文件移动历史...", "File move history...", "ファイル移動の履歴...");
            A("findMissing", "查找丢失的文件（修复\"已不存在\"）", "Find missing files (fix \"missing\")", "見つからないファイルを探す");
            A("findResult", "找回 {0} 个文件，仍有 {1} 个找不到。\n\n存放文件夹：{2}",
                "Found {0} file(s); {1} still missing.\n\nStorage folder: {2}",
                "{0} 個のファイルを見つけました。{1} 個はまだ見つかりません。\n\n保管フォルダー：{2}");
            A("locations", "文件位置", "File locations", "ファイルの場所");
            A("configDir", "配置文件夹：", "Settings folder: ", "設定フォルダー：");
            A("changeConfig", "更改配置文件位置...", "Change settings location...", "設定ファイルの場所を変更...");
            A("openLog", "打开日志文件夹", "Open log folder", "ログフォルダーを開く");
            A("resetLocations", "恢复默认位置", "Restore default locations", "既定の場所に戻す");
            A("pickConfig", "选择保存配置文件（config.xml）的文件夹", "Choose the folder for the settings file (config.xml)", "設定ファイル（config.xml）を保存するフォルダーを選択");
            A("configExists", "目标位置已经有一个 config.xml：\n{0}\n\n要用当前设置覆盖它吗？",
                "There is already a config.xml at:\n{0}\n\nOverwrite it with the current settings?",
                "移動先に config.xml が既にあります：\n{0}\n\n現在の設定で上書きしますか？");
            A("configChanged", "配置文件已移到：\n{0}", "Settings file moved to:\n{0}", "設定ファイルを移動しました：\n{0}");
            A("moveFailed", "操作失败：", "Operation failed: ", "失敗しました：");
            A("layouts", "布局", "Layouts", "レイアウト");
            A("saveLayout", "保存当前布局...", "Save current layout...", "現在のレイアウトを保存...");
            A("layoutName", "布局名称：", "Layout name:", "レイアウト名：");
            A("restoreLayout", "恢复这个布局", "Restore this layout", "このレイアウトに戻す");
            A("deleteLayout", "删除", "Delete", "削除");
            A("autoLayout", "自动备份 ", "Auto backup ", "自動バックアップ ");
            A("noLayouts", "（还没有保存的布局）", "(no saved layouts yet)", "（保存されたレイアウトはありません）");
            A("layoutSaved", "已保存布局「{0}」", "Layout \"{0}\" saved", "レイアウト「{0}」を保存しました");
            A("openConfig", "打开配置文件夹", "Open settings folder", "設定フォルダーを開く");
            A("exit", "退出（桌面图标全部恢复显示）", "Exit (all desktop icons shown again)", "終了（デスクトップのアイコンをすべて再表示）");
            A("collectMode", "隐藏格子里文件的桌面图标（文件仍在桌面）", "Hide desktop icons of files in fences (files stay on the desktop)", "ボックス内のファイルをデスクトップで非表示（ファイルはデスクトップに残る）");
            A("cantRelease", "以下文件正在使用，无法放回桌面，请先关闭它：\n{0}",
                "These files are in use and can't be moved back to the desktop. Close them first:\n{0}",
                "次のファイルは使用中のためデスクトップに戻せません。先に閉じてください：\n{0}");
            A("restoreLater", "以下文件正在使用，没能放回桌面，仍在存放文件夹里（下次启动 NewDesk 会照常显示在格子里）：\n{0}",
                "These files are in use and couldn't be moved back to the desktop. They stay in the storage folder and will show in the fences next time NewDesk starts:\n{0}",
                "次のファイルは使用中のためデスクトップに戻せませんでした。保管フォルダーに残り、次回 NewDesk 起動時にボックスに表示されます：\n{0}");
            // 桌面右键菜单（和系统桌面一样）
            A("mView", "查看(&V)", "&View", "表示(&V)");
            A("mLarge", "大图标(&R)", "La&rge icons", "大アイコン(&R)");
            A("mMedium", "中等图标(&M)", "&Medium icons", "中アイコン(&M)");
            A("mSmall", "小图标(&N)", "S&mall icons", "小アイコン(&N)");
            A("mAutoArrange", "自动排列图标(&A)", "&Auto arrange icons", "アイコンの自動整列(&A)");
            A("mAlign", "将图标与网格对齐(&I)", "Al&ign icons to grid", "アイコンを等間隔に整列(&I)");
            A("mShowIcons", "显示桌面图标(&D)", "Show &desktop icons", "デスクトップ アイコンの表示(&D)");
            A("mSortBy", "排序方式(&O)", "S&ort by", "並べ替え(&O)");
            A("mSortName", "名称", "Name", "名前");
            A("mSortSize", "大小", "Size", "サイズ");
            A("mSortType", "项目类型", "Item type", "項目の種類");
            A("mSortDate", "修改日期", "Date modified", "更新日時");
            A("mAsc", "递增(&A)", "&Ascending", "昇順(&A)");
            A("mDesc", "递减(&D)", "&Descending", "降順(&D)");
            A("textStyle", "桌面图标文字...", "Desktop icon text...", "デスクトップ アイコンの文字...");
            A("tsTitle", "桌面图标文字", "Desktop icon text", "デスクトップ アイコンの文字");
            A("tsFont", "字体：", "Font:", "フォント：");
            A("tsSize", "字号：", "Size:", "サイズ：");
            A("tsBold", "粗体", "Bold", "太字");
            A("tsBright", "文字亮度：", "Text brightness:", "文字の明るさ：");
            A("tsDefault", "恢复系统默认", "System default", "既定に戻す");
            A("mPaste", "粘贴(&P)", "&Paste", "貼り付け(&P)");
            A("mPasteLink", "粘贴快捷方式(&S)", "Paste &shortcut", "ショートカットの貼り付け(&S)");
            A("mRefresh", "刷新(&E)", "R&efresh", "最新の情報に更新(&E)");
            A("mDisplay", "显示设置(&D)", "&Display settings", "ディスプレイ設定(&D)");
            A("mPersonalize", "个性化(&R)", "Pe&rsonalize", "個人用設定(&R)");
            A("newFenceHere", "在这里新建格子", "New fence here", "ここに新しいボックス");
            A("settings", "NewDesk 设置", "NewDesk settings", "NewDesk の設定");
            A("importedDeskFence", "已导入 DeskFence 的设置：{0} 个格子、{1} 个文件、{2} 个布局（含自动备份）。",
                "Imported from DeskFence: {0} fence(s), {1} file(s), {2} layout(s) (including auto backups).",
                "DeskFence の設定を取り込みました：ボックス {0} 個、ファイル {1} 個、レイアウト {2} 個（自動バックアップを含む）。");
            A("disableDeskFenceAuto", "NewDesk 已经接替 DeskFence。\n\n要取消 DeskFence 的开机自动启动吗？（两个同时运行会出现两套格子）",
                "NewDesk now replaces DeskFence.\n\nTurn off DeskFence auto start? (Running both shows two sets of fences.)",
                "NewDesk が DeskFence を引き継ぎました。\n\nDeskFence の自動起動をオフにしますか？（両方動かすとボックスが二重に表示されます）");
            A("deskFenceRunning", "DeskFence 正在运行。\n\n请先在 DeskFence 托盘菜单里退出，再打开 NewDesk（两个同时运行会出现两套格子）。",
                "DeskFence is running.\n\nPlease exit DeskFence from its tray menu first, then start NewDesk (running both shows two sets of fences).",
                "DeskFence が実行中です。\n\nDeskFence をトレイメニューから終了してから NewDesk を起動してください（両方動かすとボックスが二重に表示されます）。");
            A("exitRestore", "退出并把收纳的图标放回桌面", "Exit and show stored icons on desktop", "終了してアイコンをデスクトップに戻す");
        }

        /// <summary>设置语言；空字符串 = 跟随系统</summary>
        public static void Set(string code)
        {
            if (string.IsNullOrEmpty(code)) code = SystemCode();
            int i = Array.IndexOf(Codes, code);
            cur = i < 0 ? 1 : i;
        }

        public static string Current { get { return Codes[cur]; } }

        public static string SystemCode()
        {
            string two = "en";
            try { two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName; } catch { }
            if (two == "zh") return "zh";
            if (two == "ja") return "ja";
            return "en";
        }

        public static string S(string key)
        {
            string[] v;
            if (map.TryGetValue(key, out v)) return v[cur];
            return key;
        }

        public static string F(string key, params object[] args)
        {
            return string.Format(S(key), args);
        }

        /// <summary>自测用：检查每个词条三种语言都有</summary>
        public static int CountIncomplete()
        {
            int n = 0;
            foreach (KeyValuePair<string, string[]> kv in map)
                foreach (string s in kv.Value) if (string.IsNullOrEmpty(s)) n++;
            return n;
        }
    }
}
