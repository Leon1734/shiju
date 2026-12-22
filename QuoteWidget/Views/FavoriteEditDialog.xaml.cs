using System.Collections.Generic;
using System.Windows;
using QuoteWidget.Models;

namespace QuoteWidget.Views;

/// <summary>收藏编辑对话框：只负责收集输入（预填 + 校验正文非空），保存动作由收藏夹窗口调用 FavoritesStore.Update 完成。</summary>
public partial class FavoriteEditDialog : Window
{
    public FavoriteEditDialog(FavoriteItem item)
    {
        InitializeComponent();
        // 用现有收藏预填：标签按空格拼回输入框（TagList.Parse 可原样还原）
        BodyBox.Text = item.Text;
        SourceBox.Text = item.Source;
        TagsBox.Text = string.Join(" ", item.Tags);
        NoteBox.Text = item.Note;
        Loaded += (_, _) =>
        {
            BodyBox.Focus();
            BodyBox.CaretIndex = BodyBox.Text.Length; // 光标落在正文末尾，方便直接续写
        };
    }

    /// <summary>收集结果（供收藏夹窗口调用 Update 用）：正文与出处去首尾空白，标签经 TagList.Parse 规范化。</summary>
    public string ResultText => BodyBox.Text.Trim();
    public string ResultSource => SourceBox.Text.Trim();
    public List<string> ResultTags => TagList.Parse(TagsBox.Text);
    public string ResultNote => NoteBox.Text;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(BodyBox.Text))
        {
            // 句子不能为空：窗口内红字提示，不关闭
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }
}
