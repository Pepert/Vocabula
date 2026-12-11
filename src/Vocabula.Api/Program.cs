using Amazon.CognitoIdentityProvider;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Vocabula.Api.Authorization;
using Vocabula.Api.Users;
using Vocabula.Core.AI;
using Vocabula.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

// Load local development settings from the repository's .env file when running
// outside Docker Compose (which injects the same variables as environment variables).
// Keys use the standard __ separator, e.g. AUTHENTICATION__COGNITO__AUTHORITY.
if (builder.Environment.IsDevelopment())
{
    var directory = new DirectoryInfo(builder.Environment.ContentRootPath);
    while (directory != null && !File.Exists(Path.Combine(directory.FullName, ".env")))
    {
        directory = directory.Parent;
    }

    if (directory != null)
    {
        var settings = File.ReadAllLines(Path.Combine(directory.FullName, ".env"))
            .Where(line => !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#'))
            .Select(line => line.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(
                parts => parts[0].Trim().Replace("__", ":"),
                parts => (string?)parts[1].Trim());

        builder.Configuration.AddInMemoryCollection(settings);
    }
}

builder.Services.AddSingleton<IMistralClient>(_ =>
{
    var apiKey = Environment.GetEnvironmentVariable("MISTRAL_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        throw new InvalidOperationException(
            "MISTRAL_API_KEY environment variable is required but not set.");
    }

    return new MistralClient(
        // Per-attempt timeout (each retry is a separate request): keeps a
        // single Mistral call well under the ALB's 60 s idle timeout.
        new HttpClient { BaseAddress = new Uri("https://api.mistral.ai/"), Timeout = TimeSpan.FromSeconds(30) },
        apiKey,
        _.GetRequiredService<ILogger<MistralClient>>());
});

builder.Services.AddSingleton<INotebookKnowledgeExtractor>(_ =>
    new NotebookKnowledgeExtractor(
        _.GetRequiredService<IMistralClient>(),
        "mistral-small-latest"));

// The generator needs stronger instruction-following than the extractor:
// it must respect the new-word cap, write logical dialogue and reuse the
// chapter recap. NOTE: mistral-large-latest is a reasoning model - it burns
// the whole output budget on chain-of-thought (finish_reason=length, invalid
// JSON, 35-55 s/call, measured), so medium is the right choice here for
// reliable structured output within the ALB timeout.
builder.Services.AddSingleton<IStoryGenerator>(_ =>
    new StoryGenerator(
        _.GetRequiredService<IMistralClient>(),
        "mistral-medium-latest"));

// Comic strips are drawn by an image API: one chapter is rendered as ONE tall
// vertical page image (webtoon style) with the dialogue lettered into the
// bubbles by the image model - no frontend overlay. Default provider is
// AniFusion (https://anifusion.ai/api/v1); COMIC_RENDERER_PROVIDER=openai
// renders the identical prompt via OpenAI's gpt-image-2.6-flare directly (A/B).
// Mistral handles all text. Rendering runs in the background and is
// not bound by the load balancer's idle timeout, so its per-request timeout
// can be much higher than the chat client's.
builder.Services.AddSingleton<IComicImageRenderer>(_ =>
{
    // A/B: COMIC_RENDERER_PROVIDER=openai renders via the OpenAI Images API
    // directly (same model/prompt as AniFusion's flare-low); default anifusion.
    var provider = Environment.GetEnvironmentVariable("COMIC_RENDERER_PROVIDER") ?? "anifusion";

    if (string.Equals(provider, "openai", StringComparison.OrdinalIgnoreCase))
    {
        var openAiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(openAiKey))
        {
            throw new InvalidOperationException(
                "OPENAI_API_KEY environment variable is required but not set.");
        }

        return new OpenAiComicRenderer(
            new HttpClient { BaseAddress = new Uri("https://api.openai.com/"), Timeout = TimeSpan.FromSeconds(120) },
            openAiKey,
            _.GetRequiredService<ILogger<OpenAiComicRenderer>>());
    }

    var anifusionKey = Environment.GetEnvironmentVariable("ANIFUSION_API_KEY");
    if (string.IsNullOrWhiteSpace(anifusionKey))
    {
        throw new InvalidOperationException(
            "ANIFUSION_API_KEY environment variable is required but not set.");
    }

    return new AnifusionComicRenderer(
        new HttpClient { BaseAddress = new Uri("https://anifusion.ai/api/v1/"), Timeout = TimeSpan.FromSeconds(120) },
        anifusionKey,
        _.GetRequiredService<ILogger<AnifusionComicRenderer>>());
});

builder.Services.AddDbContext<VocabulaDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("VocabulaDb")));

// Configure Cognito authentication
var cognitoAuthority = builder.Configuration["Authentication:Cognito:Authority"];
var cognitoAppClientId = builder.Configuration["Authentication:Cognito:AppClientId"];

if (string.IsNullOrWhiteSpace(cognitoAuthority) || string.IsNullOrWhiteSpace(cognitoAppClientId))
{
    throw new InvalidOperationException(
        "Cognito authentication configuration is missing. " +
        "Please set Authentication:Cognito:Authority and Authentication:Cognito:AppClientId.");
}

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = cognitoAuthority;
        // Keep Cognito claim names (sub, iss, client_id, token_use) unmapped
        // so authorization code and CurrentAppUser can find them by their JWT names.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = cognitoAuthority,
            ValidateAudience = false,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
        };

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                var clientId = context.Principal?.FindFirst("client_id")?.Value;
                if (clientId != cognitoAppClientId)
                {
                    context.Fail("Invalid client_id claim");
                }

                var tokenUse = context.Principal?.FindFirst("token_use")?.Value;
                if (tokenUse != "access")
                {
                    context.Fail("Token is not an access token");
                }

                var sub = context.Principal?.FindFirst("sub")?.Value;
                if (string.IsNullOrWhiteSpace(sub))
                {
                    context.Fail("Missing or empty sub claim");
                }

                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentAppUser, CurrentAppUser>();

// Account deletion: removes the user's identity from Cognito. The client
// is constructed lazily (only on the first deletion) so environments
// without AWS credentials - local runs, integration tests - never touch it.
var cognitoUserPoolId = builder.Configuration["Authentication:Cognito:UserPoolId"];
if (string.IsNullOrWhiteSpace(cognitoUserPoolId))
{
    throw new InvalidOperationException(
        "Cognito authentication configuration is missing. " +
        "Please set Authentication:Cognito:UserPoolId.");
}
builder.Services.AddSingleton<ICognitoUserDeleter>(_ =>
{
    // The region is the prefix of the pool id, e.g. "eu-west-3_eu-west-3_...".
    var region = Amazon.RegionEndpoint.GetBySystemName(cognitoUserPoolId.Split('_')[0]);
    return new CognitoUserDeleter(
        new AmazonCognitoIdentityProviderClient(region),
        cognitoUserPoolId);
});

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "Vocabula API", Version = "v1" });

    // Swagger Bearer auth configuration for Authorize button
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "Cognito access token"
    });

    // Add global security requirement. The scheme reference needs the OpenApiDocument
    // so that the requirement serializes as {"Bearer": []}; without it the requirement
    // is emitted empty and Swagger UI never attaches the token to requests.
    c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = new List<string>()
    });
});

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "Vocabula API v1");
});

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.Logger.LogInformation("Swagger UI is available at /swagger");

app.Run();
