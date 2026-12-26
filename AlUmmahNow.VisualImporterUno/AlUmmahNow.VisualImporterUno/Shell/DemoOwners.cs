using System.Net;
using System.Text;
using System.Text.Json;
using AlUmmahNow.ToolsCore.Import;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// The New channel dialog's owner field in demo frames (<c>TOOLS_DEMO=1 TOOLS_DEMO_ROLE=super_admin
/// TOOLS_DEMO_IMPORT_DIALOG=channel TOOLS_DEMO_IMPORT_CHANNEL=filled</c>). <c>TOOLS_DEMO_IMPORT_OWNER</c>:
/// <c>searching</c> (with TOOLS_DEMO_CHANNELS_MS=60000), <c>results</c>, <c>none</c>, <c>chosen</c>, <c>invited</c>,
/// <c>forbidden</c>, <c>offline</c>, <c>gone</c>, <c>unchosen</c>, <c>made</c>, <c>made-invited</c>, <c>made-self</c>; the default owner without it.
/// The people are made up.
/// </summary>
internal static class DemoOwners
{
    private static string? State => Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_OWNER");

    private static string Name(string en, string ar) => Loc.IsArabic ? ar : en;

    internal static ChannelOwner[] People =>
    [
        new("usr_0000000000000000000000000000a001", Name("Ahmad Salih", "أحمد صالح"), Email: "ahmad.salih@mail.alummahnow.net"),
        new("usr_0000000000000000000000000000a002", Name("Ahmad Salih", "أحمد صالح"), Email: "a.salih.halaqa@mail.alummahnow.net"),
        new("usr_0000000000000000000000000000a003", Name("Ahmad Idris", "أحمد إدريس"), Email: "ahmad.idris@mail.alummahnow.net", Invite: new("invited")),
        new("usr_0000000000000000000000000000a004", Name("Ahmad Nur", "أحمد نور"), Email: "ahmad.nur@mail.alummahnow.net", IsBanned: true),
    ];

    /// <summary>The server's answer to a search: by name or email.</summary>
    internal static string Found(string q) => JsonSerializer.Serialize(new
    {
        success = true,
        result = new { items = People.Where(p => new[] { p.DisplayName, p.Email }.Any(t => t!.Contains(q, StringComparison.OrdinalIgnoreCase))) },
    });

    internal static HttpResponseMessage? SearchFailure() => State switch
    {
        "forbidden" => Refuse(HttpStatusCode.Forbidden, "forbidden"),
        "offline" => throw new HttpRequestException("demo: no connection"),
        _ => null,
    };

    internal static HttpResponseMessage? CreateFailure() => State == "gone" ? Refuse(HttpStatusCode.NotFound, "user_not_found") : null;

    private static HttpResponseMessage Refuse(HttpStatusCode status, string code) =>
        new(status) { Content = new StringContent("{\"success\":false,\"code\":\"" + code + "\",\"error\":\"demo\"}", Encoding.UTF8, "application/json") };

    internal static void Drive(ContentDialog dialog, ChannelOwnerField field, Func<Task<bool>> create)
    {
        if (State is not { Length: > 0 } state) return;
        dialog.Opened += async (_, _) =>
        {
            await Task.Delay(300);
            switch (state)
            {
                case "searching" or "results" or "forbidden" or "offline": field.DemoType(Name("ahmad", "أحمد")); break;
                case "none": field.DemoType(Name("zaynab q", "زينب ق")); break;
                case "chosen": field.Picker.Choose(People[0]); break;
                case "invited": field.Picker.Choose(People[2]); break;
                case "unchosen":
                    field.Picker.Typed = "ahmad";
                    await create();
                    break;
                case "gone":
                    field.Picker.Choose(People[0]);
                    await create();
                    break;
                case "made" or "made-invited" or "made-self":
                    if (state != "made-self") field.Picker.Choose(People[state == "made" ? 0 : 2]);
                    if (await create()) dialog.Hide();
                    break;
            }
        };
    }
}
