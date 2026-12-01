using OsrsChannelBot;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddOsrsBot(builder.Configuration);
builder.Build().Run();
