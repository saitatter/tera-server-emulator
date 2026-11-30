// SPDX-License-Identifier: AGPL-3.0-only

using System.Security;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

string gameHost = Environment.GetEnvironmentVariable("TERA_GAME_HOST") ?? "127.0.0.1";
int gamePort = int.TryParse(Environment.GetEnvironmentVariable("TERA_GAME_PORT"), out int p) ? p : 7801;
int serverId = int.TryParse(Environment.GetEnvironmentVariable("TERA_SERVER_ID"), out int id) ? id : 2800;
string serverName = Environment.GetEnvironmentVariable("TERA_SERVER_NAME") ?? "TeraEmu-115.02";

app.MapGet("/health", () => Results.Ok(new { status = "ok", server = serverName }));

app.MapGet("/serverlist.xml", () =>
{
    string escapedName = SecurityElement.Escape(serverName) ?? "TeraEmu";
    string xml = $"""
        <?xml version="1.0" encoding="utf-8"?>
        <serverlist>
          <server>
            <id>{serverId}</id>
            <ip>{gameHost}</ip>
            <port>{gamePort}</port>
            <category sort="1">PvE</category>
            <name raw_name="{escapedName}"><![CDATA[{serverName}]]></name>
            <crowdness sort="1">Low</crowdness>
            <open sort="1">Low</open>
            <permission_mask>0x00000000</permission_mask>
            <server_stat>0x00000001</server_stat>
            <popup><![CDATA[Welcome to {serverName}]]></popup>
            <language>en</language>
          </server>
        </serverlist>
        """;

    return Results.Content(xml, "application/xml; charset=utf-8");
});

app.Run("http://127.0.0.1:8080");
