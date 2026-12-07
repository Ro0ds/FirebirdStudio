using Avalonia.Controls;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class ExecutionPlanWindow : Window
{
    public ExecutionPlanWindow(string plan, Action<string> copy)
    {
        InitializeComponent();
        PlanText.Text = plan;
        CopyButton.Click += (_, _) => copy(plan);
        CloseButton.Click += (_, _) => Close();
    }
}
