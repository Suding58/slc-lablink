using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Classroom.Client;
using Microsoft.Web.WebView2.Core;

namespace Classroom.Desktop;

internal sealed record Feed(string Id, string Label, string Path, string Token, bool Focus = false,
    bool Control = false, bool ExtendedInput = false, bool NativeCapture = false, bool Offline = false, string? Address = null,
    string? IdentityLabel = null, string? LastSeenLabel = null, string? CaptureError = null, bool SeparateCursor = false,
    bool Paused = false, bool ImagesHidden = false, string? SnapshotKey = null, bool DesktopUnavailable = false);
internal sealed record PlayerMessage(string Kind, string? Id, InputAction? Input, string? State,
    int Width = 0, int Height = 0, string? Transport = null, int? Fps = null, int? RoundTripMs = null,
    int? BufferMs = null);

internal sealed class PlayerBridge
{
    private readonly CoreWebView2 web;
    private readonly Uri player;
    private readonly bool expanded;
    private IReadOnlyList<Feed> current = Array.Empty<Feed>();
    private bool actualPixels;
    private bool ready;
    private string[]? visibleDesks;
    private int overviewSize = 184;
    private string? selectedDesk;
    private (string Title, string Detail, string Tone)? viewerStatus;

    public event Action<PlayerMessage>? MessageReceived;
    public bool IsReady => ready;

    public PlayerBridge(CoreWebView2 web, Uri origin, string? certificateSha256 = null, bool expanded = false,
        bool presentation = false)
    {
        this.web = web;
        this.expanded = expanded;
        player = new Uri(origin, presentation ? "player.html?presentation=1" : "player.html");
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.AreBrowserAcceleratorKeysEnabled = false;
        if (certificateSha256 is not null)
            web.ServerCertificateErrorDetected += (_, args) =>
            {
                if (!Uri.TryCreate(args.RequestUri, UriKind.Absolute, out var request) ||
                    request.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority)) return;
                var errors = args.ErrorStatus switch
                {
                    CoreWebView2WebErrorStatus.CertificateIsInvalid => System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors,
                    CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect => System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch,
                    _ => System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable
                };
                using var certificate = X509Certificate2.CreateFromPem(args.ServerCertificate.ToPemEncoding());
                if (TlsPin.MatchesOrigin(certificateSha256, certificate, errors, origin))
                    args.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
            };
        web.NewWindowRequested += (_, args) => args.Handled = true;
        web.NavigationStarting += (_, args) =>
            args.Cancel = !string.Equals(args.Uri, player.AbsoluteUri, StringComparison.Ordinal);
        web.NavigationStarting += (_, args) => { if (!args.Cancel) ready = false; };
        web.WebMessageReceived += (_, args) =>
        {
            if (!string.Equals(args.Source, player.AbsoluteUri, StringComparison.Ordinal)) return;
            try
            {
                var message = JsonSerializer.Deserialize<PlayerMessage>(args.WebMessageAsJson, Config.Json);
                if (message?.Kind == "ready")
                {
                    ready = true;
                    SetFeeds(current);
                    SendOverview();
                    SendViewerStatus();
                }
                else if (message is not null)
                {
                    MessageReceived?.Invoke(message);
                }
            }
            catch (JsonException) { }
        };
        web.Navigate(player.AbsoluteUri);
    }

    public void SetFeeds(IReadOnlyList<Feed> feeds, bool? actual = null)
    {
        current = feeds;
        if (actual is { } value) actualPixels = value;
        if (ready)
            web.PostWebMessageAsJson(JsonSerializer.Serialize(new { kind = "feeds", feeds, expanded, actualPixels }, Config.Json));
    }

    public void SetOverview(string[] visible, int tileSize, string? selected)
    {
        if (tileSize == overviewSize && selectedDesk == selected && visibleDesks is not null && visibleDesks.SequenceEqual(visible)) return;
        visibleDesks = visible;
        overviewSize = tileSize;
        selectedDesk = selected;
        SendOverview();
    }

    private void SendOverview()
    {
        if (ready && !expanded)
            web.PostWebMessageAsJson(JsonSerializer.Serialize(new
            { kind = "filter", visible = visibleDesks, tileSize = overviewSize, selected = selectedDesk }, Config.Json));
    }

    public void SetViewerStatus(string title, string detail, string tone)
    {
        if (viewerStatus == (title, detail, tone)) return;
        viewerStatus = (title, detail, tone);
        SendViewerStatus();
    }

    private void SendViewerStatus()
    {
        if (ready && expanded && viewerStatus is { } state)
            web.PostWebMessageAsJson(JsonSerializer.Serialize(new { kind = "viewer-status", state.Title, state.Detail, state.Tone }, Config.Json));
    }
}
