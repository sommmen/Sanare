namespace Sanare.Sample;

/// <summary>
/// A build-to-order configurator in one static page: a size select that updates a price in the page, and a file input whose
/// script shows the chosen file's name, size and first line, which is what a caller-provided file is checked against.
/// </summary>
internal static class ConfiguratorPage
{
    public const string Html = """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Shelf configurator</title></head>
        <body>
          <h1>Shelf configurator</h1>
          <label for="size">Size</label>
          <select id="size">
            <option value="S">Small</option>
            <option value="M">Medium</option>
            <option value="L">Large</option>
          </select>
          <p>Price: <span id="price">€ 19.00</span></p>
          <label for="upload">Drawing</label>
          <input type="file" id="upload">
          <ul>
            <li>Name: <span id="upload-name"></span></li>
            <li>Size: <span id="upload-size"></span></li>
            <li>First line: <span id="upload-line"></span></li>
            <li>Input value: <span id="upload-value"></span></li>
          </ul>
          <script>
            const prices = { S: 19, M: 29, L: 39 };
            const size = document.getElementById('size');
            const upload = document.getElementById('upload');
            size.addEventListener('change', () => {
              document.getElementById('price').textContent = '€ ' + prices[size.value].toFixed(2);
            });
            upload.addEventListener('change', async () => {
              const file = upload.files[0];
              const text = await file.text();
              document.getElementById('upload-name').textContent = file.name;
              document.getElementById('upload-size').textContent = String(file.size);
              document.getElementById('upload-line').textContent = text.split('\n')[0];
              document.getElementById('upload-value').textContent = upload.value;
            });
          </script>
        </body>
        </html>
        """;
}
