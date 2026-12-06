await Page.GotoAsync(Url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
await Page.WaitForFunctionAsync("() => window.$pdpAllData && window.$pdpAllData.techSpecs && window.$pdpAllData.techSpecs.tables");

var raw = await Page.EvaluateAsync<string>(@"() => {
  const n = x => (x || '').replace(/\s+/g, ' ').trim();
  const out = [];
  for (const t of window.$pdpAllData.techSpecs.tables || [])
    for (const sp of t.specs || []) {
      const d = new DOMParser().parseFromString(sp.text || '', 'text/html');
      d.querySelectorAll('br').forEach(b => b.replaceWith(' '));
      out.push({ headline: sp.headline || '', text: n(d.body.textContent), items: [...d.querySelectorAll('li')].map(li => n(li.textContent)) });
    }
  return JSON.stringify(out);
}");

var specs = new List<(string Headline, string Text, List<string> Items)>();
using (var doc = JsonDocument.Parse(raw))
{
    foreach (var e in doc.RootElement.EnumerateArray())
        specs.Add((e.GetProperty("headline").GetString() ?? "", e.GetProperty("text").GetString() ?? "",
            e.GetProperty("items").EnumerateArray().Select(i => i.GetString() ?? "").Where(i => i.Length > 0).ToList()));
}

(string Headline, string Text, List<string> Items)? Spec(string pattern)
{
    foreach (var s in specs)
        if (Regex.IsMatch(s.Headline, pattern, RegexOptions.IgnoreCase)) return s;
    return null;
}

double Num(string s) => double.Parse(s.Replace(',', '.'), CultureInfo.InvariantCulture);
Match M(string text, string pattern) => Regex.Match(text, pattern, RegexOptions.IgnoreCase);
List<string>? ListOf(string pattern)
{
    var s = Spec(pattern);
    return s == null || s.Value.Items.Count == 0 ? null : s.Value.Items;
}

var result = new Dictionary<string, object?>();

var meta = await Page.EvaluateAsync<string>(@"() => {
  const n = x => (x || '').replace(/\s+/g, ' ').trim();
  let product = null;
  for (const s of document.querySelectorAll('script[type=""application/ld+json""]')) {
    try {
      const j = JSON.parse(s.textContent);
      if (j && j['@type'] === 'Product') { product = j; break; }
    } catch (e) { }
  }
  const h1 = document.querySelector('h1');
  const offers = product && product.offers ? [].concat(product.offers)[0] : null;
  const price = offers && offers.price != null ? Number(offers.price) : null;
  return JSON.stringify({
    name: product && product.name ? n(product.name) : (h1 ? n(h1.textContent) : null),
    title: h1 ? n(h1.textContent) : null,
    price: Number.isFinite(price) ? price : null
  });
}");
using (var metaDoc = JsonDocument.Parse(meta))
{
    var m = metaDoc.RootElement;
    result["name"] = m.GetProperty("name").ValueKind == JsonValueKind.String ? m.GetProperty("name").GetString() : null;
    result["title"] = m.GetProperty("title").ValueKind == JsonValueKind.String ? m.GetProperty("title").GetString() : null;
    result["price"] = m.GetProperty("price").ValueKind == JsonValueKind.Number ? m.GetProperty("price").GetDouble() : null;
}
var bat = Spec("^batterij|battery");
if (bat != null)
{
    var t = bat.Value.Text;
    var cap = M(t, @"(\d[\d.,]*)\s*mAh");
    var rapid = M(t, @"rapid\s*charge|snel\s*laden");
    var rc = M(t, @"(\d+)\s*minuten\s*=\s*(\d+)\s*%");
    var ad = M(t, @"(\d+(?:[.,]\d+)?)\s*W\s*adapter");
    result["battery"] = new Dictionary<string, object?>
    {
        ["capacityMah"] = cap.Success ? int.Parse(Regex.Replace(cap.Groups[1].Value, @"\D", ""), CultureInfo.InvariantCulture) : null,
        ["rapidChargeSupported"] = rapid.Success ? true : null,
        ["rapidChargeMinutes"] = rc.Success ? int.Parse(rc.Groups[1].Value, CultureInfo.InvariantCulture) : null,
        ["rapidChargePercent"] = rc.Success ? int.Parse(rc.Groups[2].Value, CultureInfo.InvariantCulture) : null,
        ["rapidChargeAdapterW"] = ad.Success ? Num(ad.Groups[1].Value) : null,
    };
}
else result["battery"] = null;

var audio = Spec("^audio");
if (audio != null)
{
    var words = new Dictionary<string, int> { ["een"] = 1, ["één"] = 1, ["twee"] = 2, ["drie"] = 3, ["vier"] = 4, ["zes"] = 6 };
    int? Count(string noun)
    {
        foreach (var item in audio.Value.Items)
        {
            var m = M(item, @"(\d+|\p{L}+)\s*(?:x\s*)?" + noun);
            if (!m.Success) continue;
            var v = m.Groups[1].Value.ToLowerInvariant();
            if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return n;
            if (words.TryGetValue(v, out var w)) return w;
        }
        return null;
    }
    result["audio"] = new Dictionary<string, object?>
    {
        ["speakerCount"] = Count("luidspreker"),
        ["microphoneCount"] = Count("microfoon"),
    };
}
else result["audio"] = null;

var cam = Spec("^camera");
if (cam != null)
{
    var front = cam.Value.Items.FirstOrDefault(i => Regex.IsMatch(i, "^voorkant|front", RegexOptions.IgnoreCase));
    var rear = cam.Value.Items.FirstOrDefault(i => Regex.IsMatch(i, "^achterkant|rear", RegexOptions.IgnoreCase));
    bool? Af(string s) => Regex.IsMatch(s, "vaste\\s*focus|fixed", RegexOptions.IgnoreCase) ? false
        : Regex.IsMatch(s, "autofocus", RegexOptions.IgnoreCase) ? true : null;
    var fm = front == null ? null : Regex.Matches(front, @"(\d+(?:[.,]\d+)?)\s*MP", RegexOptions.IgnoreCase).Select(m => Num(m.Groups[1].Value)).OrderByDescending(x => x).ToList();
    var rm = rear == null ? Match.Empty : M(rear, @"(\d+(?:[.,]\d+)?)\s*MP");
    result["camera"] = new Dictionary<string, object?>
    {
        ["frontMegapixels"] = fm != null && fm.Count > 0 ? fm : null,
        ["frontAutofocus"] = front == null ? null : Af(front),
        ["rearMegapixels"] = rm.Success ? Num(rm.Groups[1].Value) : null,
        ["rearAutofocus"] = rear == null ? null : Af(rear),
    };
}
else result["camera"] = null;

var ports = Spec("poort|ports");
if (ports != null && ports.Value.Items.Count > 0)
{
    var items = ports.Value.Items;
    var usb = items.FirstOrDefault(i => Regex.IsMatch(i, "USB[-\\s]?C", RegexOptions.IgnoreCase));
    var gb = usb == null ? Match.Empty : M(usb, @"(\d+(?:[.,]\d+)?)\s*Gbps");
    result["ports"] = new Dictionary<string, object?>
    {
        ["list"] = items,
        ["usbCSpeedGbps"] = gb.Success ? Num(gb.Groups[1].Value) : null,
        ["usbCSupportsCharging"] = usb == null ? null : Regex.IsMatch(usb, "opladen|charging", RegexOptions.IgnoreCase),
        ["usbCSupportsAudio"] = usb == null ? null : Regex.IsMatch(usb, "audio", RegexOptions.IgnoreCase),
        ["keyboardPogoPinConnector"] = items.Any(i => Regex.IsMatch(i, "pogo", RegexOptions.IgnoreCase)),
        ["microSdCardSlot"] = items.Any(i => Regex.IsMatch(i, @"micro\s*-?sd", RegexOptions.IgnoreCase)),
    };
}
else result["ports"] = null;

var wl = Spec("draadloos|wireless");
if (wl != null)
{
    var wifiItem = wl.Value.Items.FirstOrDefault(i => Regex.IsMatch(i, "wi-?fi", RegexOptions.IgnoreCase)) ?? "";
    var btItem = wl.Value.Items.FirstOrDefault(i => Regex.IsMatch(i, "bluetooth", RegexOptions.IgnoreCase)) ?? "";
    var wg = M(wifiItem, @"wi-?fi\s*(\d+)");
    var bands = Regex.Matches(wifiItem, @"(\d+(?:[.,]\d+)?)\s*GHz", RegexOptions.IgnoreCase).Select(m => Num(m.Groups[1].Value)).Distinct().ToList();
    var bt = M(btItem, @"Bluetooth\D*?(\d+(?:[.,]\d+)?)");
    result["wireless"] = new Dictionary<string, object?>
    {
        ["wifiGeneration"] = wg.Success ? int.Parse(wg.Groups[1].Value, CultureInfo.InvariantCulture) : null,
        ["wifiBandsGhz"] = bands.Count > 0 ? bands : null,
        ["bluetoothVersion"] = bt.Success ? bt.Groups[1].Value.Replace(',', '.') : null,
        ["wwan5gOptional"] = Regex.IsMatch(wl.Value.Text, @"5G\s*WWAN", RegexOptions.IgnoreCase) && Regex.IsMatch(wl.Value.Text, "optioneel|optional", RegexOptions.IgnoreCase) ? true : null,
    };
}
else result["wireless"] = null;

result["sensors"] = ListOf("sensor");

var dim = Spec("afmeting|dimension");
if (dim != null)
{
    var mmLine = dim.Value.Items.FirstOrDefault(i => i.Contains("mm")) ?? "";
    var inLine = dim.Value.Items.FirstOrDefault(i => i.Contains('″') || i.Contains('"')) ?? "";
    var mm = M(mmLine, @"(\d+(?:[.,]\d+)?)\s*mm\s*[×x]\s*(\d+(?:[.,]\d+)?)\s*mm\s*[×x]\s*(\d+(?:[.,]\d+)?)\s*mm");
    var mmBump = M(mmLine, @"(\d+(?:[.,]\d+)?)\s*mm\s*inclusief");
    var inch = M(inLine, @"(\d+(?:[.,]\d+)?)\s*[″""]\s*[×x]\s*(\d+(?:[.,]\d+)?)\s*[″""]\s*[×x]\s*(\d+(?:[.,]\d+)?)\s*[″""]");
    var inBump = M(inLine, @"(\d+(?:[.,]\d+)?)\s*[″""]\s*inclusief");
    result["dimensions"] = new Dictionary<string, object?>
    {
        ["heightMm"] = mm.Success ? Num(mm.Groups[1].Value) : null,
        ["widthMm"] = mm.Success ? Num(mm.Groups[2].Value) : null,
        ["depthMm"] = mm.Success ? Num(mm.Groups[3].Value) : null,
        ["depthWithCameraBumpMm"] = mmBump.Success ? Num(mmBump.Groups[1].Value) : null,
        ["heightInches"] = inch.Success ? Num(inch.Groups[1].Value) : null,
        ["widthInches"] = inch.Success ? Num(inch.Groups[2].Value) : null,
        ["depthInches"] = inch.Success ? Num(inch.Groups[3].Value) : null,
        ["depthWithCameraBumpInches"] = inBump.Success ? Num(inBump.Groups[1].Value) : null,
    };
}
else result["dimensions"] = null;

var wt = Spec("gewicht|weight");
var wm = wt == null ? Match.Empty : M(wt.Value.Text, @"(\d+(?:[.,]\d+)?)\s*g\b");
result["weightGrams"] = wm.Success ? Num(wm.Groups[1].Value) : null;

var pen = Spec("^pen$|stylus");
if (pen != null)
{
    var t = pen.Value.Text;
    var notIncluded = Regex.IsMatch(t, @"niet\s+inbegrepen|niet\s+meegeleverd", RegexOptions.IgnoreCase);
    var inc = Regex.IsMatch(t, "inbegrepen|meegeleverd", RegexOptions.IgnoreCase);
    var model = M(t, @"^(.*?)\s+(?:niet\s+)?(?:inbegrepen|meegeleverd)");
    result["pen"] = new Dictionary<string, object?>
    {
        ["included"] = notIncluded ? false : inc ? true : null,
        ["model"] = model.Success ? model.Groups[1].Value.Trim() : null,
    };
}
else result["pen"] = null;

var kb = Spec("toetsenbord|keyboard");
result["keyboardIncluded"] = kb == null ? null
    : Regex.IsMatch(kb.Value.Text, "optioneel|apart verkrijgbaar|optional", RegexOptions.IgnoreCase) ? false
    : Regex.IsMatch(kb.Value.Text, "inbegrepen|meegeleverd", RegexOptions.IgnoreCase) ? true : null;

result["certifications"] = ListOf("certificer");
result["compatibleAccessories"] = ListOf("compatibele accessoires");
result["preinstalledSoftware"] = ListOf("software");
var box = Spec("in de doos|box");
result["boxContents"] = box != null && box.Value.Items.Count > 0 ? box.Value.Items : null;

if (box != null)
{
    var t = box.Value.Text;
    bool? included = Regex.IsMatch(t, @"niet langer een inbegrepen oplaad|geen oplaad|no longer include", RegexOptions.IgnoreCase) ? false
        : box.Value.Items.Any(i => Regex.IsMatch(i, "adapter|wandoplader|charger", RegexOptions.IgnoreCase)) ? true : null;
    var min = M(t, @"minimaal\s+(\d+(?:[.,]\d+)?)\s*W");
    var max = M(t, @"maximaal\s+(\d+(?:[.,]\d+)?)\s*W");
    var rec = M(t, @"(Lenovo[^.]*?)\s+wordt aanbevolen");
    result["charger"] = new Dictionary<string, object?>
    {
        ["included"] = included,
        ["minimumRequiredPowerW"] = min.Success ? Num(min.Groups[1].Value) : null,
        ["maximumSupportedPowerW"] = max.Success ? Num(max.Groups[1].Value) : null,
        ["recommendedCharger"] = rec.Success ? rec.Groups[1].Value.Trim() : null,
        ["usbPowerDeliverySupported"] = Regex.IsMatch(t, @"USB Power Delivery|USB PD", RegexOptions.IgnoreCase) ? true : null,
    };
}
else result["charger"] = null;

return JsonSerializer.Serialize(result);