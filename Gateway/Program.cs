using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);
var services = new Dictionary<string, string>
{
    ["orders"] = builder.Configuration["ORDERS_URL"] ?? "http://localhost:5101",
    ["accounts"] = builder.Configuration["PAYMENTS_URL"] ?? "http://localhost:5102"
};
var routes = services.Keys.Select(name => new RouteConfig
{
    RouteId = name, ClusterId = name,
    Match = new RouteMatch { Path = "/api/" + name + "/{**rest}" }
});
var clusters = services.Select(service => new ClusterConfig
{
    ClusterId = service.Key,
    Destinations = new Dictionary<string, DestinationConfig>
    {
        ["primary"] = new() { Address = service.Value }
    }
});
builder.Services.AddReverseProxy().LoadFromMemory(routes.ToList(), clusters.ToList());
var app = builder.Build();
app.MapGet("/health", () => Results.Ok());
app.MapReverseProxy();
app.Run();
