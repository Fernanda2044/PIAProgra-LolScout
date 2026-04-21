// ════════════════════════════════════════════════════════════════
//  LoL Scout — Backend C# ASP.NET Core 8
//  Actúa como proxy entre el frontend y la Riot Games API
//  para evitar restricciones de CORS.
//
//  INSTALACIÓN RÁPIDA:
//    dotnet new webapi -n LolScout
//    Reemplaza Program.cs con este archivo
//    dotnet add package Microsoft.AspNetCore.Cors
//    dotnet run
// ════════════════════════════════════════════════════════════════

using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

// ── CORS: permite que el frontend HTML acceda al backend ──
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
        policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
});

builder.Services.AddHttpClient("riot", client =>
{
    // ⚠ IMPORTANTE: Pon aquí tu API key de https://developer.riotgames.com
    client.DefaultRequestHeaders.Add("X-Riot-Token", "RGAPI-6f0e8bb4-a7da-4951-904c-912ad1ee270d");
    client.Timeout = TimeSpan.FromSeconds(15);
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

app.UseCors("AllowFrontend");
app.UseSwagger();
app.UseSwaggerUI();

// ════════════════════════════════════════════════════════════════
//  ENDPOINT PRINCIPAL: GET /api/lol/player
//  Parámetros:
//    name     — Game name (ej: Faker)
//    tag      — Tag line (ej: KR1)
//    region   — Routing region: americas | europe | asia | sea
//    platform — Platform: na1, lan1, kr, euw1, etc.
// ════════════════════════════════════════════════════════════════
app.MapGet("/api/lol/player", async (
    [FromQuery] string name,
    [FromQuery] string tag,
    [FromQuery] string region,
    [FromQuery] string platform,
    IHttpClientFactory factory) =>
{
    var http = factory.CreateClient("riot");

    try
    {
        // ── 1. Obtener PUUID desde Riot Account API ──
        var accountUrl = $"https://{region}.api.riotgames.com/riot/account/v1/accounts/by-riot-id/{Uri.EscapeDataString(name)}/{Uri.EscapeDataString(tag)}";
        var accountRes = await http.GetAsync(accountUrl);

        if (!accountRes.IsSuccessStatusCode)
        {
            var code = (int)accountRes.StatusCode;
            return Results.Json(new { message = code == 404
                ? $"Invocador '{name}#{tag}' no encontrado."
                : $"Error de Riot API ({code}). Verifica tu API key." }, statusCode: code);
        }

        var account = await accountRes.Content.ReadFromJsonAsync<RiotAccount>();
        if (account?.Puuid is null)
            return Results.Json(new { message = "Respuesta inválida de Riot." }, statusCode: 500);

        // ── 2. Obtener Summoner data (nivel + profileIconId) ──
        var summonerUrl = $"https://{platform}.api.riotgames.com/lol/summoner/v4/summoners/by-puuid/{account.Puuid}";
        var summonerRes = await http.GetAsync(summonerUrl);

        RiotSummoner? summoner = null;
        if (summonerRes.IsSuccessStatusCode)
            summoner = await summonerRes.Content.ReadFromJsonAsync<RiotSummoner>();

        // ── 3. Obtener Liga / Rango (RANKED_SOLO_5x5) ──
        RiotLeague? league = null;
        if (summoner?.Id is not null)
        {
            var leagueUrl = $"https://{platform}.api.riotgames.com/lol/league/v4/entries/by-summoner/{summoner.Id}";
            var leagueRes = await http.GetAsync(leagueUrl);
            if (leagueRes.IsSuccessStatusCode)
            {
                var leagues = await leagueRes.Content.ReadFromJsonAsync<List<RiotLeague>>();
                league = leagues?.FirstOrDefault(l => l.QueueType == "RANKED_SOLO_5x5")
                       ?? leagues?.FirstOrDefault();
            }
        }

        // ── 4. Obtener historial de partidas (últimas 20) ──
        var matchIds = new List<string>();
        var matchUrl = $"https://{region}.api.riotgames.com/lol/match/v5/matches/by-puuid/{account.Puuid}/ids?queue=420&start=0&count=20";
        var matchRes = await http.GetAsync(matchUrl);
        if (matchRes.IsSuccessStatusCode)
            matchIds = await matchRes.Content.ReadFromJsonAsync<List<string>>() ?? new();

        // ── 5. Calcular KDA y campeones recientes ──
        double totalKills = 0, totalDeaths = 0, totalAssists = 0;
        int matchCount = 0;
        var championsPlayed = new Dictionary<string, int>();

        // Procesa hasta 10 partidas para no saturar la rate limit
        var matchesToProcess = matchIds.Take(10).ToList();
        var matchTasks = matchesToProcess.Select(id =>
            http.GetAsync($"https://{region}.api.riotgames.com/lol/match/v5/matches/{id}"));

        var matchResponses = await Task.WhenAll(matchTasks);

        foreach (var mRes in matchResponses)
        {
            if (!mRes.IsSuccessStatusCode) continue;
            try
            {
                var match = await mRes.Content.ReadFromJsonAsync<RiotMatch>();
                var participant = match?.Info?.Participants?
                    .FirstOrDefault(p => p.Puuid == account.Puuid);

                if (participant is null) continue;

                totalKills   += participant.Kills;
                totalDeaths  += participant.Deaths;
                totalAssists += participant.Assists;
                matchCount++;

                var champ = participant.ChampionName;
                if (!string.IsNullOrEmpty(champ))
                    championsPlayed[champ] = championsPlayed.GetValueOrDefault(champ) + 1;
            }
            catch { /* ignora partidas con error de parseo */ }
        }

        // Top 5 campeones más jugados
        var topChampions = championsPlayed
            .OrderByDescending(kv => kv.Value)
            .Take(5)
            .Select(kv => kv.Key)
            .ToList();

        // KDA promedio
        double avgK = matchCount > 0 ? totalKills   / matchCount : 0;
        double avgD = matchCount > 0 ? totalDeaths  / matchCount : 0;
        double avgA = matchCount > 0 ? totalAssists / matchCount : 0;

        // ── 6. Armar respuesta ──
        var response = new PlayerResponse
        {
            GameName       = account.GameName ?? name,
            TagLine        = account.TagLine ?? tag,
            Platform       = platform,
            SummonerLevel  = summoner?.SummonerLevel ?? 0,
            ProfileIconId  = summoner?.ProfileIconId ?? 29,
            Tier           = league?.Tier ?? "UNRANKED",
            Rank           = league?.Rank ?? "",
            LeaguePoints   = league?.LeaguePoints ?? 0,
            Wins           = league?.Wins ?? 0,
            Losses         = league?.Losses ?? 0,
            TotalGames     = (league?.Wins ?? 0) + (league?.Losses ?? 0),
            Kills          = avgK,
            Deaths         = avgD,
            Assists        = avgA,
            Champions      = topChampions
        };

        return Results.Ok(response);
    }
    catch (HttpRequestException ex)
    {
        return Results.Json(new { message = $"Error de red: {ex.Message}" }, statusCode: 503);
    }
    catch (Exception ex)
    {
        return Results.Json(new { message = $"Error interno: {ex.Message}" }, statusCode: 500);
    }
});

app.Run();

// ════════════════════════════════════════════════════════════════
//  DTOs — Riot Games API
// ════════════════════════════════════════════════════════════════
record RiotAccount
{
    [JsonPropertyName("puuid")]    public string? Puuid    { get; init; }
    [JsonPropertyName("gameName")] public string? GameName { get; init; }
    [JsonPropertyName("tagLine")]  public string? TagLine  { get; init; }
}

record RiotSummoner
{
    [JsonPropertyName("id")]             public string? Id            { get; init; }
    [JsonPropertyName("puuid")]          public string? Puuid         { get; init; }
    [JsonPropertyName("summonerLevel")]  public int     SummonerLevel { get; init; }
    [JsonPropertyName("profileIconId")] public int     ProfileIconId { get; init; }
}

record RiotLeague
{
    [JsonPropertyName("queueType")]     public string? QueueType     { get; init; }
    [JsonPropertyName("tier")]          public string? Tier          { get; init; }
    [JsonPropertyName("rank")]          public string? Rank          { get; init; }
    [JsonPropertyName("leaguePoints")] public int     LeaguePoints  { get; init; }
    [JsonPropertyName("wins")]          public int     Wins          { get; init; }
    [JsonPropertyName("losses")]        public int     Losses        { get; init; }
}

record RiotMatch
{
    [JsonPropertyName("info")] public MatchInfo? Info { get; init; }
}

record MatchInfo
{
    [JsonPropertyName("participants")] public List<MatchParticipant>? Participants { get; init; }
}

record MatchParticipant
{
    [JsonPropertyName("puuid")]        public string? Puuid        { get; init; }
    [JsonPropertyName("championName")] public string? ChampionName { get; init; }
    [JsonPropertyName("kills")]        public int     Kills        { get; init; }
    [JsonPropertyName("deaths")]       public int     Deaths       { get; init; }
    [JsonPropertyName("assists")]      public int     Assists      { get; init; }
    [JsonPropertyName("win")]          public bool    Win          { get; init; }
}

// ════════════════════════════════════════════════════════════════
//  Respuesta al frontend
// ════════════════════════════════════════════════════════════════
record PlayerResponse
{
    public string       GameName      { get; init; } = "";
    public string       TagLine       { get; init; } = "";
    public string       Platform      { get; init; } = "";
    public int          SummonerLevel { get; init; }
    public int          ProfileIconId { get; init; }
    public string       Tier          { get; init; } = "UNRANKED";
    public string       Rank          { get; init; } = "";
    public int          LeaguePoints  { get; init; }
    public int          Wins          { get; init; }
    public int          Losses        { get; init; }
    public int          TotalGames    { get; init; }
    public double       Kills         { get; init; }
    public double       Deaths        { get; init; }
    public double       Assists       { get; init; }
    public List<string> Champions     { get; init; } = new();
}
