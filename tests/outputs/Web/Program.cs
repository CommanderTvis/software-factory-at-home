var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorPages();
var app = builder.Build();
app.MapRazorPages();
app.MapGet("/shelf", () => Text.Printer.Describe(new Core.Shelf().Add("Emma", 474)));
app.Run();

public partial class Program;
