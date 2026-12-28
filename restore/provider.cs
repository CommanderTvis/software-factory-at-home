#!/usr/bin/env dotnet
// Поставщик пароля для restore/private.cs: говорит с NuGet и с движком по протоколу плагинов 2.0.0.
// SFAH_PROVIDER: right — верный пароль, none — «не знаю», second — верный только со второго раза. Что спросили, дописывается в SFAH_PROVIDER_LOG.
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true

using System.Text.Json.Nodes;

var output = Console.Out;
var greeting = new JsonObject { ["RequestId"] = Guid.NewGuid().ToString(), ["Type"] = "Request", ["Method"] = "Handshake", ["Payload"] = new JsonObject { ["ProtocolVersion"] = "2.0.0", ["MinimumProtocolVersion"] = "2.0.0" } };
Send(greeting);
while (Console.ReadLine() is { } line)
{
    var message = JsonNode.Parse(line)!;
    var method = (string)message["Method"]!;
    if ((string)message["Type"]! != "Request")
        continue;
    if (method == "Close")
        return;
    var payload = new JsonObject { ["ResponseCode"] = "Success" };
    switch (method)
    {
        case "Handshake":
            payload["ProtocolVersion"] = "2.0.0";
            break;
        case "GetOperationClaims":
            payload = new JsonObject { ["Claims"] = new JsonArray("Authentication") };
            break;
        case "GetAuthenticationCredentials":
            var isRetry = (bool)message["Payload"]!["IsRetry"]!;
            File.AppendAllText(Environment.GetEnvironmentVariable("SFAH_PROVIDER_LOG")!, $"{message["Payload"]!["Uri"]} retry={isRetry} noninteractive={message["Payload"]!["IsNonInteractive"]}\n");
            var kind = Environment.GetEnvironmentVariable("SFAH_PROVIDER");
            payload = kind == "none" ? new JsonObject { ["ResponseCode"] = "NotFound" } : new JsonObject
            {
                ["ResponseCode"] = "Success", ["Username"] = "robot", ["Password"] = kind == "second" && !isRetry ? "stale" : "Tr0ub4dor-feed",
                ["AuthenticationTypes"] = new JsonArray("Basic"),
            };
            // Долгий вход: сторона, которая ждёт, узнаёт о нём из сообщений о ходе работы, а запрос записи в журнал ждёт ответа.
            Send(new JsonObject { ["RequestId"] = Guid.NewGuid().ToString(), ["Type"] = "Request", ["Method"] = "Log", ["Payload"] = new JsonObject { ["LogLevel"] = "Minimal", ["Message"] = "provider was asked" } });
            Send(new JsonObject { ["RequestId"] = (string)message["RequestId"]!, ["Type"] = "Progress", ["Method"] = method, ["Payload"] = new JsonObject { ["Percentage"] = 0.5 } });
            break;
    }
    Send(new JsonObject { ["RequestId"] = (string)message["RequestId"]!, ["Type"] = "Response", ["Method"] = method, ["Payload"] = payload });
}

void Send(JsonObject message)
{
    output.WriteLine(message.ToJsonString());
    output.Flush();
}
