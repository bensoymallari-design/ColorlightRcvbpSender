using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ColorlightRcvbpSender.Core;

public sealed record DetectedCard(
    string Title,
    string Detail,
    bool LooksLike5A75E,
    int SenderIndex,
    int PortIndex,
    int ReceiverIndex);

public static class LocalAddress
{
    public static (string Host, int Port) Parse(string host, string portText, int fallbackPort)
    {
        host = host.Trim();
        if (!int.TryParse(portText.Trim(), out var port))
            port = fallbackPort;
        if (port is < 1 or > 65535)
            throw new InvalidOperationException("Port must be between 1 and 65535.");
        if (!IsLocal(host))
            throw new InvalidOperationException("Use a local address such as 127.0.0.1 or the player IP on your LAN.");
        return (host, port);
    }

    private static bool IsLocal(string host)
    {
        if (host is "localhost" or "127.0.0.1")
            return true;
        var parts = host.Split('.');
        if (parts.Length != 4 || parts.Any(part => !int.TryParse(part, out var n) || n is < 0 or > 255))
            return false;
        var a = int.Parse(parts[0]);
        var b = int.Parse(parts[1]);
        return a is 10 or 127
            || (a == 192 && b == 168)
            || (a == 172 && b is >= 16 and <= 31)
            || (a == 169 && b == 254);
    }
}

public sealed class PlayerClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };

    public async Task<IReadOnlyList<DetectedCard>> DetectAsync(string host, string port, string user, string password)
    {
        var target = LocalAddress.Parse(host, port, 80);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"http://{target.Host}:{target.Port}/api/smart_read_serial_info?portIndex=256&intent=scanReceiverCard");
        AddAuth(request, user, password);
        using var response = await Send(request, target.Host);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("The player rejected the login. Check the password for this firmware.");
        var json = await ReadJson(response);
        return ParseCards(json);
    }

    public async Task SendAsync(string host, string port, string user, string password, int portIndex, int receiverIndex, byte[] file, bool save)
    {
        var target = LocalAddress.Parse(host, port, 80);
        var query = $"type=file&portIndex={portIndex}&receiverIndex={receiverIndex}&isSend={(save ? "false" : "true")}";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{target.Host}:{target.Port}/api/set_rcv_params?{query}")
        {
            Content = new ByteArrayContent(file)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        AddAuth(request, user, password);
        using var response = await Send(request, target.Host);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("The player rejected the login. Check the password for this firmware.");
        var json = await ReadJson(response);
        var error = json.TryGetProperty("errorCode", out var code) ? code.GetInt32() : 0;
        var apiError = json.TryGetProperty("apiErrorCode", out var api) ? api.GetInt32() : 0;
        if (!response.IsSuccessStatusCode || error != 0 || apiError != 0)
            throw new InvalidOperationException($"The player returned error {error}.");
    }

    public async Task<byte[]> ReadBackAsync(string host, string port, string user, string password, int portIndex, int receiverIndex)
    {
        var target = LocalAddress.Parse(host, port, 80);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"http://{target.Host}:{target.Port}/api/rcv_params_file?portIndex={portIndex}&receiverIndex={receiverIndex}&returnType=file");
        AddAuth(request, user, password);
        using var response = await Send(request, target.Host);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("The player rejected the login.");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        if (!response.IsSuccessStatusCode || bytes.Length < 36)
            throw new InvalidOperationException("The player did not return a parameter file.");
        return bytes;
    }

    private static IReadOnlyList<DetectedCard> ParseCards(JsonElement json)
    {
        var cards = new List<DetectedCard>();
        if (json.TryGetProperty("netWorkPort", out var ports) && ports.ValueKind == JsonValueKind.Array)
        {
            foreach (var port in ports.EnumerateArray())
                AddPort(cards, port);
        }
        else
        {
            AddPort(cards, json);
        }
        return cards;
    }

    private static void AddPort(List<DetectedCard> cards, JsonElement port)
    {
        var portIndex = port.TryGetProperty("portNumber", out var number) ? number.GetInt32() : 0;
        if (!port.TryGetProperty("receiveCard", out var list) || list.ValueKind != JsonValueKind.Array)
            return;
        foreach (var card in list.EnumerateArray())
        {
            var oneBased = card.TryGetProperty("cltIndex", out var index) ? index.GetInt32() : 1;
            var model = card.TryGetProperty("productType", out var type) ? type.GetString() ?? "Receiving card" : "Receiving card";
            var firmware = card.TryGetProperty("productCode", out var code) ? code.GetString() ?? "" : "";
            var receiverIndex = Math.Max(0, oneBased - 1);
            cards.Add(new DetectedCard(
                model,
                $"port {portIndex} · card {receiverIndex} · firmware {firmware}",
                model.Contains("5A-75E", StringComparison.OrdinalIgnoreCase) || model.Contains("5A75E", StringComparison.OrdinalIgnoreCase),
                0,
                portIndex,
                receiverIndex));
        }
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request, string host)
    {
        try
        {
            return await _http.SendAsync(request);
        }
        catch (TaskCanceledException)
        {
            throw new InvalidOperationException($"{host} did not answer within 8 seconds.");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException($"Could not reach {host}. Check the cable, the address, and that the device is powered.");
        }
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text).RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The player did not return JSON.");
        }
    }

    private static void AddAuth(HttpRequestMessage request, string user, string password)
    {
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{(string.IsNullOrWhiteSpace(user) ? "admin" : user)}:{password}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
    }
}

public sealed class CltClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public async Task<IReadOnlyList<DetectedCard>> DetectAsync(string host, string port)
    {
        var target = LocalAddress.Parse(host, port, 8086);
        var devices = await Post(target, "processor/searchAllDevice", new { });
        if (devices.TryGetProperty("data", out var data) &&
            data.TryGetProperty("deviceSet", out var sets) &&
            sets.ValueKind == JsonValueKind.Array)
        {
            JsonElement? chosen = null;
            foreach (var set in sets.EnumerateArray())
            {
                if (set.TryGetProperty("bCurrentDeviceSet", out var current) && current.GetBoolean())
                    chosen = set;
            }
            chosen ??= sets.GetArrayLength() > 0 ? sets[0] : null;
            if (chosen is { } chosenSet &&
                chosenSet.TryGetProperty("bNetConnected", out var net) && net.GetBoolean() &&
                chosenSet.TryGetProperty("bCurrentDeviceSet", out var isCurrent) && !isCurrent.GetBoolean() &&
                chosenSet.TryGetProperty("ipAddress", out var ip))
            {
                await Post(target, "processor/changeDeviceSet", new { ipAddress = ip.GetString() });
            }
        }

        var detected = await Post(target, "receiver/detectAllDevice", new { });
        var cards = new List<DetectedCard>();
        if (!detected.TryGetProperty("data", out var detectData) ||
            !detectData.TryGetProperty("deviceList", out var list) ||
            list.ValueKind != JsonValueKind.Array)
            return cards;

        foreach (var card in list.EnumerateArray())
        {
            var sender = card.GetProperty("senderIndex").GetInt32();
            var portIndex = card.GetProperty("portIndex").GetInt32();
            var receiver = card.GetProperty("receiverIndex").GetInt32();
            var model = card.TryGetProperty("typeVersion", out var version) ? version.GetString() ?? "" : "";
            try
            {
                var info = await Post(target, "receiver/getInformation", new { senderIndex = sender, portIndex, receiverIndex = receiver });
                if (info.TryGetProperty("data", out var infoData) && infoData.TryGetProperty("typeVersion", out var typeVersion))
                    model = typeVersion.GetString() ?? model;
            }
            catch (InvalidOperationException)
            {
                // The card list is still useful when the detail request fails.
            }

            cards.Add(new DetectedCard(
                string.IsNullOrWhiteSpace(model) ? "Receiving card" : model,
                $"sender {sender} · port {portIndex} · card {receiver}",
                model.Contains("5A-75E", StringComparison.OrdinalIgnoreCase),
                sender,
                portIndex,
                receiver));
        }
        return cards;
    }

    public async Task SendAsync(string host, string port, DetectedCard card, string filePath, bool save)
    {
        var target = LocalAddress.Parse(host, port, 8086);
        await Post(target, "receiver/saveBasicParamFromFile", new
        {
            senderIndex = card.SenderIndex,
            portIndex = card.PortIndex,
            receiverIndex = card.ReceiverIndex,
            bSave = save,
            filePathName = filePath
        });
    }

    public async Task ReadBackAsync(string host, string port, DetectedCard card, string filePath)
    {
        var target = LocalAddress.Parse(host, port, 8086);
        await Post(target, "receiver/readBasicParamToFile", new
        {
            senderIndex = card.SenderIndex,
            portIndex = card.PortIndex,
            receiverIndex = card.ReceiverIndex,
            filePathName = filePath
        });
    }

    private async Task<JsonElement> Post((string Host, int Port) target, string command, object data)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{target.Host}:{target.Port}/{command}")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { command, data }), Encoding.UTF8, "application/json")
        };
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request);
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException($"Nothing answered at {target.Host}:{target.Port}. Start CLTPlatform, then detect again.");
        }
        catch (TaskCanceledException)
        {
            throw new InvalidOperationException($"CLTPlatform at {target.Host}:{target.Port} did not answer in time.");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            JsonElement json;
            try
            {
                json = JsonDocument.Parse(text).RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("CLTPlatform did not return JSON.");
            }
            var code = json.TryGetProperty("code", out var codeValue) ? codeValue.GetInt32() : 0;
            if (code != 20000)
            {
                var message = json.TryGetProperty("message", out var messageValue) ? messageValue.GetString() : $"CLTPlatform code {code}";
                throw new InvalidOperationException(message);
            }
            return json;
        }
    }
}
