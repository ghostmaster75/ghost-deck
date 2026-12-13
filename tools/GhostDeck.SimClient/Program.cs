using System.Net.Http.Json;

var baseUrl = args.FirstOrDefault() ?? "http://127.0.0.1:5189";
using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

Console.WriteLine($"Connected ghost-deck simulator to {baseUrl}");
Console.WriteLine("Commands: [1] knob1+  [2] knob1-  [m] mute  [p] play/pause  [s] sync ui  [q] quit");

while (true)
{
    var key = Console.ReadKey(true).KeyChar;
    if (key == 'q') break;

    object? payload = key switch
    {
        '1' => new { source = "knob_1", action = "rotate", delta = 2 },
        '2' => new { source = "knob_1", action = "rotate", delta = -2 },
        'm' => new { source = "knob_1", action = "press", delta = 0 },
        'p' => new { source = "tile", action = "media_play", delta = 0 },
        _ => null
    };

    if (key == 's')
    {
        var sync = await http.GetStringAsync("/ui/sync?clientId=sim&pageId=main");
        Console.WriteLine("SYNC => " + sync);
        continue;
    }

    if (payload is not null)
    {
        var resp = await http.PostAsJsonAsync("/hw_input", payload);
        Console.WriteLine("INPUT => " + await resp.Content.ReadAsStringAsync());
    }
}
