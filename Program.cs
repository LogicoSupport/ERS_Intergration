using ERS_Intergration.Controllrts;
using ERS_Intergration.DataContext;
using ERS_Intergration.Models;
using ERS_Intergration.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
 builder.Services.AddScoped<InvoiceMapper>();
builder.Services.AddScoped<ApiKeyFilter>();
builder.Services.AddScoped<GraphEmailSender>();
builder.Services.AddHostedService<PendingRecoveryWorker>();
builder.Services.AddScoped<InvoiceEmailService>();
builder.Services.AddScoped<FiscalisationService>();
builder.Services.AddHostedService<AutoPushWorker>();
builder.Services.AddHostedService<InvoiceEmailWorker>();
builder.Services.AddSingleton<InvoiceEmailRenderer>();
builder.Services.AddScoped<AutoPushService>();
builder.Services.AddSingleton<LdapAuthService>();
builder.Services.AddScoped<AdminService>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddScoped<RuntimeSettings>();

builder.Services.AddHttpClient<SdcClient>(c =>
{
    c.BaseAddress = new Uri(builder.Configuration["SDC:Url"]!.TrimEnd('/') + "/");
    c.Timeout = TimeSpan.FromSeconds(30);
    c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
});
builder.Services.AddControllers();
builder.Services.AddHostedService<AutoPushWorker>();
builder.Services.Configure<AutoPushOptions>(builder.Configuration.GetSection("AutoPush"));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection("EmailSettings"));

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddDbContext<SapDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("SAP")));
builder.Services.AddDbContext<FiscalDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("Fiscal")));
builder.Services.AddDbContext<EmaDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("EMA")));
builder.Services.AddScoped<FiscalisationService>();
builder.Services.Configure<LdapOptions>(builder.Configuration.GetSection("Ldap"));
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection("Jwt"));
var jwt = builder.Configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
if (jwt.Key.Length < 32)
    throw new InvalidOperationException("Jwt:Key is missing or shorter than 32 characters.");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;   // keep "name" and "role" as TokenService writes them
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Key)),
            ValidateIssuerSigningKey = true,
            NameClaimType = "name",
            RoleClaimType = "role"
        };
    });
builder.Services.AddOpenApi();
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll",
        builder =>
        {
            builder.AllowAnyOrigin()
                   .AllowAnyHeader()
                   .AllowAnyMethod();
        });

    options.AddPolicy("AllowFrontend", builder =>
    {
        builder.WithOrigins("http://0.0.0.0:8080") // Specific origin for production
               .AllowAnyHeader()
               .AllowAnyMethod();
    });
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}
app.UseCors("AllowAll");
app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();
