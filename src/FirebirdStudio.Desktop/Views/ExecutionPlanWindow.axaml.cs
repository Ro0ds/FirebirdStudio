using Avalonia.Controls;
using Avalonia.Styling;
using FirebirdStudio.Desktop.Sql;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class ExecutionPlanWindow : Window
{
    public ExecutionPlanWindow(string plan, Action<string> copy)
    {
        InitializeComponent();
        PlanText.TextArea.TextView.LineTransformers.Insert(
            0, new FirebirdPlanText.Colorizer(() => ActualThemeVariant == ThemeVariant.Dark));
        ActualThemeVariantChanged += (_, _) => PlanText.TextArea.TextView.Redraw();
        PlanText.Text = FirebirdPlanText.Format(plan);
        CopyButton.Click += (_, _) => copy(plan);
        CloseButton.Click += (_, _) => Close();
    }
}
