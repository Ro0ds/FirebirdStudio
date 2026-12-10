using FirebirdStudio.Application.Sql;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class SettingsWindow
{
    private const string FormatterExample = """
        select c.id, c.name, sum(o.total) as order_total
        from customer c join orders o on o.customer_id = c.id
        where c.active = 1 and o.cancelled = 0
        and o.total > (select avg(total) from orders where cancelled = 0)
        group by c.id, c.name having sum(o.total) > 100
        order by order_total desc
        """;

    private bool IsFormatterLayoutValid => CustomLayoutBox.IsChecked != true ||
        SqlFormatterOptions.IsValidLayout(FormatterLayoutBox.Text);

    private void InitializeFormatter(SqlFormatterOptions options)
    {
        CustomLayoutBox.IsCheckedChanged += (_, _) => UpdateFormatterPreview();
        FormatterLayoutBox.TextChanged += (_, _) => UpdateFormatterPreview();
        FormatterIndentBox.ValueChanged += (_, _) => UpdateFormatterPreview();
        FormatterSemicolonBox.SelectionChanged += (_, _) => UpdateFormatterPreview();
        FormatterWrapBox.IsCheckedChanged += (_, _) => UpdateFormatterPreview();
        FormatterWrapColumnBox.ValueChanged += (_, _) => UpdateFormatterPreview();
        ResetFormatterButton.Click += (_, _) => ShowFormatterOptions(new());
        ShowFormatterOptions(options);
    }

    private void ShowFormatterOptions(SqlFormatterOptions options)
    {
        FormatterLayoutBox.Text = options.Layout ?? SqlFormatterOptions.DefaultLayout;
        CustomLayoutBox.IsChecked = options.UseCustomLayout;
        FormatterIndentBox.Value = Math.Clamp(options.IndentSpaces, 1, 16);
        FormatterSemicolonBox.SelectedIndex = Enum.IsDefined(options.FinalSemicolon) ? (int)options.FinalSemicolon : 0;
        FormatterWrapColumnBox.Value = options.WrapColumn > 0 ? Math.Clamp(options.WrapColumn, 40, 240) : 80;
        FormatterWrapBox.IsChecked = options.WrapColumn > 0;
        UpdateFormatterPreview();
    }

    private SqlFormatterOptions ReadFormatterOptions() => new()
    {
        UseCustomLayout = CustomLayoutBox.IsChecked == true,
        Layout = FormatterLayoutBox.Text ?? string.Empty,
        IndentSpaces = (int)(FormatterIndentBox.Value ?? 4),
        FinalSemicolon = (SqlFinalSemicolon)Math.Max(0, FormatterSemicolonBox.SelectedIndex),
        WrapColumn = FormatterWrapBox.IsChecked == true ? (int)(FormatterWrapColumnBox.Value ?? 80) : 0
    };

    private void UpdateFormatterPreview()
    {
        FormatterLayoutBox.IsReadOnly = CustomLayoutBox.IsChecked != true;
        FormatterWrapColumnBox.IsEnabled = FormatterWrapBox.IsChecked == true;
        FormatterLayoutError.IsVisible = !IsFormatterLayoutValid;
        FormatterPreviewBox.Text = IsFormatterLayoutValid
            ? FirebirdSqlFormatter.Format(FormatterExample, ReadFormatterOptions()) : string.Empty;
        UpdateSaveAvailability();
    }

    private void UpdateSaveAvailability() =>
        SaveSettingsButton.IsEnabled = IsFormatterLayoutValid && !PaletteValidationText.IsVisible && _engineDownload is null;
}
