using System.Diagnostics;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FirebirdStudio.Core.Connections;
using FirebirdStudio.Infrastructure.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed record IsqlFileExecution(string Executable, ConnectionProfile Profile, string Password, string File);

    private async Task QueueIsqlFileAsync()
    {
        if (SelectedConnection is not { } profile || _sqlQueueClosed || _openingSqlScript)
            return;
        var editor = GetActiveSqlEditorTab();
        var executable = _preferences.IsqlExecutablePath;
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
        {
            ReportError(T("ExecuteIsqlFile"), T("IsqlExecutableRequired"), editor);
            return;
        }

        _openingSqlScript = true;
        QueuedSqlExecution? request = null;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T("ExecuteIsqlFile"),
                FileTypeFilter = [new FilePickerFileType(T("SqlScript")) { Patterns = ["*.sql", "*.ddl", "*.dml"] }, FilePickerFileTypes.All]
            });
            if (files.Count == 0)
                return;
            if (files[0].TryGetLocalPath() is not { } scriptFile)
            {
                ReportError(T("ExecuteIsqlFile"), T("IsqlLocalFileRequired"), editor);
                return;
            }

            if (editor.Transaction?.IsOpen == true)
            {
                ReportError(T("ExecuteIsqlFile"), T("IsqlSeparateTransaction"), editor);
                return;
            }

            string? password = string.Empty;
            if (profile.ServerType != ConnectionServerType.Embedded)
            {
                string? notice = null;
                try { password = await _credentialStore.GetPasswordAsync(profile.Id); }
                catch (Exception exception)
                {
                    password = null;
                    notice = T("CredentialStoreUnavailable", exception.Message);
                }

                if (password is null)
                {
                    var prompt = new ConnectionPasswordWindow(profile.Name, credentialStoreNotice: notice, allowRememberPassword: false);
                    await prompt.ShowDialog(this);
                    password = prompt.Password;
                    prompt.ClearCapturedPassword();
                    if (password is null)
                        return;
                }
            }

            if (_sqlQueueClosed || editor.IsClosing || !_sqlEditors.Contains(editor))
                return;
            request = new QueuedSqlExecution(null, Path.GetFileName(scriptFile), null)
            {
                Isql = new IsqlFileExecution(executable, profile, password, scriptFile)
            };
        }
        catch (Exception exception)
        {
            ReportError(T("ExecuteIsqlFile"), exception, editor: editor);
        }
        finally { _openingSqlScript = false; }
        if (request is not null)
            await EnqueueSqlExecutionAsync(editor, request);
    }

    private async Task ExecuteQueuedIsqlAsync(SqlEditorState editor, QueuedSqlExecution request)
    {
        var job = request.Isql!;
        var label = T("ExecuteIsqlFile");
        if (editor.Transaction?.IsOpen == true ||
            (job.Profile.ServerType == ConnectionServerType.Embedded &&
                _sessionManager.GetActiveSessions().Any(session => session.ProfileId == job.Profile.Id)))
        {
            ReportError(label, T(editor.Transaction?.IsOpen == true ? "IsqlSeparateTransaction" : "IsqlDisconnectEmbedded"), editor);
            return;
        }

        var output = GetSqlOutput(editor);
        using var cancellation = new CancellationTokenSource();
        request.StartedAt = DateTimeOffset.Now;
        request.StartTimestamp = Stopwatch.GetTimestamp();
        request.Cancellation = cancellation;
        editor.Running = request;
        try
        {
            await CloseSqlResultPagesAsync(editor);
            output.Results.ShowRunning();
            output.Messages.CurrentStatus.Text = T("IsqlRunningFile", request.Sql, job.Profile.Name);
            SelectSqlOutputTab(editor, showMessages: true);
            UpdateActionAvailability();
            var exitCode = await Task.Run(() => FirebirdIsqlRunner.ExecuteAsync(job.Executable, job.Profile, job.Password,
                job.File, async (chunk, isError) => await Dispatcher.UIThread.InvokeAsync(() =>
                    AddMessage(isError ? "Error" : "Information", isError ? T("IsqlErrorOutput") : T("IsqlOutput"),
                        chunk, editor)), cancellation.Token), cancellation.Token);

            if (exitCode != 0)
            {
                output.Results.ShowFailed();
                ReportError(label, T("IsqlExitCode", exitCode), editor);
                return;
            }
            var completed = T("IsqlCompleted");
            output.Results.ShowExternalCompleted(completed);
            output.Messages.CurrentStatus.Text = completed;
            AddMessage("Success", label, completed, editor);
        }
        catch (OperationCanceledException)
        {
            output.Results.ShowCancelled();
            ReportInformation(label, T("QueryCancelledStatus"), editor);
        }
        catch (Exception exception)
        {
            output.Results.ShowFailed();
            ReportError(label, exception, job.Password, editor);
        }
        finally
        {
            await request.CancellationRequest;
            editor.Running = null;
            request.Cancellation = null;
            UpdateActionAvailability();
        }
    }
}
