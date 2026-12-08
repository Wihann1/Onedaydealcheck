# Deal Check

A personal price tracker for onedayonly.co.za.

- `scraper/` reads the pages listed in `pages.txt` once a day and records every deal's price.
- `data/latest.json` holds today's deals; `data/history.json` holds the lowest and previous price seen for each product; `data/daily/` keeps one CSV per day.
- `index.html` shows today's deals with a rating based on that history.
- `.github/workflows/daily.yml` runs the scraper shortly after midnight South African time, and again before dawn as a backup. It can also be started by hand from the Actions tab.

To add another page (for example Extra Time or Clearance), add a line to `pages.txt`:

    Extra Time | https://www.onedayonly.co.za/...

To run it on your own machine, from this folder:

    dotnet run --project scraper
