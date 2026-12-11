# Honor and Lenovo tablets side by side

One run of each vendor's flow, filled into the same shapes: `TabletListing` and `TabletDetail` for the lister and
the product pages, and [`tablet-specs.schema.json`](../Sanare.Sample/Schemas/tablet-specs.schema.json) for the specs.
The two flagship tablets are the Lenovo Yoga Tab Gen 2 and the HONOR MagicPad4. A dash means that site's page does
not state the field, so the script left it null.

Run on 2026-12-07 with `daily-coding` through OmniRoute and the CloakBrowser backend (the Lenovo specs came from the
script committed in [canary/](../../canary), run on Scrapling). Both sites are live and change, so rerunning gives
other values.

## Catalog fields

| Field | Lenovo Yoga Tab Gen 2 | HONOR MagicPad4 |
| --- | --- | --- |
| Lister | `https://www.lenovo.com/nl/nl/tablets/results/` | `https://www.honor.com/benelux/tablets/` |
| Product page | `.../yoga-tab-series/lenovo-yoga-tab-gen-2/zaj00083se` | `https://www.honor.com/benelux/tablets/honor-magicpad-4/` |
| Name | Yoga Tab Gen 2 11.1" (8GB 256GB) - Seashell + Pen | HONOR MagicPad4 |
| Part number | ZAJ00083SE | – (Honor shows none) |

The Lenovo row is the first entry of the Yoga Tab Gen 2 run; the Honor row the first of the six tablets its lister
shows. Prices are left out of these tables on purpose: Honor's Benelux product page states none and Lenovo's discounted price changes with
promotions, so only specifications both sites state are compared. The HONOR MagicPad4 does have a price, in the
[Honor Benelux shop](https://beneluxshop.honor.com/products/honor-magicpad4); see [Honor price](#honor-price).

## Specs

| Field | Lenovo Yoga Tab Gen 2 | HONOR MagicPad4 |
| --- | --- | --- |
| `name` | Lenovo Yoga Tab Gen 2 | HONOR MagicPad4 |
| `title` | Lenovo Yoga Tab Gen 2 | HONOR MagicPad4 |
| `battery.capacityMah` | 11000 | 10100 |
| `battery.rapidChargeSupported` | yes | yes |
| `battery.rapidChargeMinutes` | 60 | – |
| `battery.rapidChargePercent` | 80 | – |
| `battery.rapidChargeAdapterW` | 68 | 66 |
| `audio.speakerCount` | 4 | 8 |
| `audio.microphoneCount` | 2 | – |
| `camera.frontMegapixels` | 8, 0.3 | 9 |
| `camera.frontAutofocus` | no | no |
| `camera.rearMegapixels` | 13 | 13 |
| `camera.rearAutofocus` | yes | yes |
| `ports.list` | USB-C® (USB 5 Gbps) (opladen/audio), 3-punts pogo-pin (voor toetsenbordverbinding), MicroSD-kaartsleuf | – |
| `ports.usbCSpeedGbps` | 5 | – |
| `ports.usbCSupportsCharging` | yes | – |
| `ports.usbCSupportsAudio` | yes | – |
| `ports.keyboardPogoPinConnector` | yes | – |
| `ports.microSdCardSlot` | yes | – |
| `wireless.wifiGeneration` | 7 | 7 |
| `wireless.wifiBandsGhz` | 2.4, 5 | 2.4, 5 |
| `wireless.bluetoothVersion` | 6 | 6.0 |
| `wireless.wwan5gOptional` | yes | – |
| `sensors` | Versnellingsmeter(G), Hall, RGB, ToF | – |
| `dimensions.heightMm` | 172.98 | 178.8 |
| `dimensions.widthMm` | 250.6 | 273.4 |
| `dimensions.depthMm` | 6.2 | 4.8 |
| `dimensions.depthWithCameraBumpMm` | 8.56 | – |
| `dimensions.heightInches` | 6.81 | – |
| `dimensions.widthInches` | 9.87 | – |
| `dimensions.depthInches` | 0.24 | – |
| `dimensions.depthWithCameraBumpInches` | 0.34 | – |
| `weightGrams` | 480 | 450 |
| `pen.included` | yes | no |
| `pen.model` | Lenovo Tab Pen Pro 2 | HONOR Magic-Pencil 3 |
| `keyboardIncluded` | no | no |
| `certifications` | Flicker-vrij, Full care-scherm, TÜV Rheinland-gecertificeerd Low Blue Light (hardware), TÜV 4K High Visual Clarity, Wifi 7-gecertificeerd | – |
| `compatibleAccessories` | Folio-behuizing, Lenovo 68 W USB-C® wandoplader, Lenovo Tab Pen Pro 2, 2-in-1-toetsenbordpakket | HONOR Magic-Pencil 3, HONOR MagicPad4 Smart Keyboard |
| `preinstalledSoftware` | 37 items | – |
| `boxContents` | Lenovo Yoga Tab Gen 2, Lenovo Tab Pen Pro 2 met één extra penpunt, USB Type-C® 2.0-oplaadkabel, Pin voor MicroSD-kaartsleuf, Beknopte handleiding en veiligheidsinformatie, Garantie | Tablet x1, Batterij (inbegrepen) x1, Type-C-kabel x1, Snelstartgids x1, Garantiekaart (afhankelijk van de markt) x1 |
| `charger.included` | no | no |
| `charger.minimumRequiredPowerW` | 15 | – |
| `charger.maximumSupportedPowerW` | 45 | – |
| `charger.recommendedCharger` | Lenovo 68W USB-C Wall Charger | – |
| `charger.usbPowerDeliverySupported` | yes | – |

## Honor price

The product page has no price, but the shop its "Nu kopen" button opens does: it is a Shopify store whose product JSON
(`https://beneluxshop.honor.com/products/honor-magicpad4.json`) lists four euro variants (699.9 to 899.9). The `single`
command takes it as a second, small extraction next to the specs: `--price-url` and `--price-schema`
([`honor-magicpad-4-shop.schema.json`](../Sanare.Sample/Schemas/honor-magicpad-4-shop.schema.json)) run through the same
`ScriptedExtractor` path as the specs, which are extracted with `tablet-specs.schema.json` minus its `price` property. The
two results are merged into one object that validates against `tablet-specs.schema.json`: a value the product page filled
wins, and `price` is the lowest variant price as a plain euro number. The run prints the variant it came from. On
2026-12-11 that was 699.9, `Grey/Standaardpakket 8GB+256GB`, and [honor-magicpad-4.json](honor-magicpad-4.json) holds it.

## How it was made

```powershell
dotnet run --project samples/Sanare.Sample -- catalog --vendor honor --out samples/comparison/honor-catalog.json
dotnet run --project samples/Sanare.Sample -- catalog --vendor lenovo --detail-template "www.lenovo.com/nl/nl/p/tablets/android-tablets/yoga-tab-series/lenovo-yoga-tab-gen-2/*" --out samples/comparison/lenovo-yoga-tab-gen-2-catalog.json
dotnet run --project samples/Sanare.Sample -- single https://www.honor.com/benelux/tablets/honor-magicpad-4/ --schema samples/Sanare.Sample/Schemas/tablet-specs.schema.json --price-url https://beneluxshop.honor.com/products/honor-magicpad4.json --price-schema samples/Sanare.Sample/Schemas/honor-magicpad-4-shop.schema.json
dotnet run --project samples/Sanare.Sample -- single https://www.lenovo.com/nl/nl/p/tablets/android-tablets/yoga-tab-series/lenovo-yoga-tab-gen-2/len103y0003 --schema samples/Sanare.Sample/Schemas/tablet-specs.schema.json --expect samples/Sanare.Sample/Schemas/lenovo-yoga-tab-gen-2.expected.json
```

The commands still collect prices: `catalog` writes `price` and `discountedPrice` for every entry and product page, reports
price mismatches between them, and `tablet-specs.schema.json` still requests `price`. Those shared schemas stay as they are;
the committed catalog files and the Lenovo specs are the output with the price fields filtered out, so a rerun differs only
when a vendor changes the product. The Honor specs keep the shop price from the priced `single` run above. After the commands,
save the `single` outputs as the two spec files, then filter the catalogs and the Lenovo specs (price mismatches go too):

```powershell
foreach ($file in 'honor-catalog', 'lenovo-yoga-tab-gen-2-catalog') {
    $path = "samples/comparison/$file.json"
    $items = Get-Content $path -Raw | ConvertFrom-Json
    foreach ($item in $items) {
        foreach ($part in $item.entry, $item.detail) {
            $part.PSObject.Properties.Remove('price')
            $part.PSObject.Properties.Remove('discountedPrice')
        }
        $item.mismatches = @($item.mismatches | Where-Object { $_.field -notin 'price', 'discounted price' })
    }
    ConvertTo-Json $items -Depth 10 | Set-Content $path
}
$path = 'samples/comparison/lenovo-yoga-tab-gen-2.json'
$spec = Get-Content $path -Raw | ConvertFrom-Json
$spec.PSObject.Properties.Remove('price')
ConvertTo-Json $spec -Depth 10 | Set-Content $path
```

Raw output: [honor-catalog.json](honor-catalog.json) (6 tablets), [lenovo-yoga-tab-gen-2-catalog.json](lenovo-yoga-tab-gen-2-catalog.json)
(8 variants), [honor-magicpad-4.json](honor-magicpad-4.json) and [lenovo-yoga-tab-gen-2.json](lenovo-yoga-tab-gen-2.json) (the specs;
the Lenovo one matched all 45 fields of its hand-checked expected JSON).