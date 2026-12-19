using Sidro.Api;
using Sidro.Api.Security;

var app = SidroApiHost.Build(args);

var auth = app.Services.GetRequiredService<SidroAuthService>();
var startupCode = auth.IssueOneTimeCode(TimeSpan.FromHours(12));
var listenUrl = app.Configuration["Sidro:ListenUrl"] ?? "http://127.0.0.1:5180";

Console.WriteLine($"Sidro v3 API pokrenut na {listenUrl}");
Console.WriteLine($"Brzi pristup (jednokratni link): {listenUrl}/?code={startupCode}");

app.Run();

public partial class Program { }
