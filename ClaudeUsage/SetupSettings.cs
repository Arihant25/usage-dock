using System;
using System.Text.Json.Nodes;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace ClaudeUsage;

/// <summary>
/// What Command Palette shows under Settings &gt; Extensions &gt; Usage Dock. Without it that page
/// only lists the commands with hotkey and alias options, which reads as if there were no way to
/// connect. It also shows which files are in use, for when the numbers look wrong.
/// </summary>
internal sealed partial class SetupSettings : ICommandSettings
{
    private readonly SetupPage _page;

    public SetupSettings(UsageService service) => _page = new SetupPage(service);

    public IContentPage SettingsPage => _page;

    private sealed partial class SetupPage : ContentPage
    {
        private readonly SetupForm _form;

        public SetupPage(UsageService service)
        {
            Id = AppInfo.SetupId;
            Name = "Settings";
            Title = "Usage Dock settings";
            Icon = IconHelpers.FromRelativePath(@"Assets\StoreLogo.png");
            _form = new SetupForm(service);

            // The provider and this page live as long as the process, so there is nothing to detach.
            service.Changed += _form.Refresh;
            _form.Refresh();
        }

        public override IContent[] GetContent() => [_form];
    }

    private sealed partial class SetupForm : FormContent
    {
        private readonly UsageService _service;

        public SetupForm(UsageService service)
        {
            _service = service;
            TemplateJson = Template;
        }

        public void Refresh()
        {
            var connected = ClaudeSettingsConnector.IsConnected();
            var snap = _service.Latest;
            DataJson = new JsonObject
            {
                ["connected"] = connected,
                ["status"] = connected ? "Connected to Claude Code" : "Not connected to Claude Code",
                ["settingsFile"] = AppInfo.ClaudeSettingsFile,
                ["dataFile"] = AppInfo.DataFile,
                ["lastReading"] = snap is null
                    ? "None yet"
                    : snap.UpdatedAt.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture),
            }.ToJsonString();
        }

        public override ICommandResult SubmitForm(string inputs, string data)
        {
            string? action = null;
            try
            {
                action = JsonNode.Parse(string.IsNullOrEmpty(data) ? "{}" : data)?["action"]?.GetValue<string>();
            }
            catch
            {
            }

            if (action is not ("connect" or "disconnect"))
            {
                return CommandResult.KeepOpen();
            }

            var message = ConnectCommand.Run(connect: action == "connect");
            Refresh();
            return CommandResult.ShowToast(new ToastArgs { Message = message, Result = CommandResult.KeepOpen() });
        }

        private const string Template = """
        {
          "type": "AdaptiveCard",
          "$schema": "http://adaptivecards.io/schemas/adaptive-card.json",
          "version": "1.5",
          "body": [
            { "type": "TextBlock", "text": "${status}", "weight": "bolder", "size": "medium" },
            { "type": "TextBlock", "$when": "${!connected}", "wrap": true, "isSubtle": true,
              "text": "Usage Dock reads your limits from Claude Code's status line. Connecting adds a small bridge in front of your existing status line command, so your current status line keeps working. It is not an account sign-in, and nothing is sent anywhere. Then right-click the Dock, choose Edit, and add the Usage Dock band." },
            { "type": "TextBlock", "$when": "${connected}", "wrap": true, "isSubtle": true,
              "text": "Usage appears after your next Claude Code response. Usage from claude.ai or the desktop app counts toward the same limits but only shows up after that. Disconnect before uninstalling." },
            { "type": "FactSet", "spacing": "medium", "facts": [
              { "title": "Claude Code settings", "value": "${settingsFile}" },
              { "title": "Saved usage", "value": "${dataFile}" },
              { "title": "Last reading", "value": "${lastReading}" } ] }
          ],
          "actions": [
            { "type": "Action.Submit", "$when": "${!connected}", "title": "Connect to Claude Code", "data": { "action": "connect" } },
            { "type": "Action.Submit", "$when": "${connected}", "title": "Disconnect from Claude Code", "data": { "action": "disconnect" } }
          ]
        }
        """;
    }
}
