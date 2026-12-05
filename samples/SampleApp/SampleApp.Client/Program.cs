using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

builder.Services.AddDirectUploadClient(o => o.Resumable = true);

await builder.Build().RunAsync();
