# Daybreak addons

The addons listed on the Browse tab of Daybreak's Addons page. Every addon here has been reviewed by the Daybreak team.

## How it works

Each addon is one file in `addons/`, named after the addon's id:

```json
// addons/yourname.weather.json
{
  "source": "https://github.com/yourname/weather-addon",
  "commit": "3f2c9e1b0a7d4c5e8f6a1b2c3d4e5f6a7b8c9d0e",
  "project": "src/Weather.csproj"
}
```

- `source`: the addon's git repository, over https. Its source has to be public.
- `commit`: the full commit hash that was reviewed. Only this commit is built.
- `project`: the addon's `.csproj`, relative to the repository root.

Name, author, description and version come from the addon's own `addon.json`. Its `id` has to match the file name here.

When a change is merged, the addon is built from that exact commit, zipped, and listed in a signed `catalog.json`. Daybreak only accepts a catalog with a valid signature, and checks each download against the hash in it.

## Submitting or updating an addon

Open a pull request that adds or changes your file in `addons/`. For an update, point `commit` at the new commit and raise `version` in your `addon.json`. A version that's already listed can't be replaced.

## The tool

`tools/catalog.cs` builds and signs the catalog. It needs the .NET 10 SDK and git:

```
dotnet run tools/catalog.cs -- build out --previous https://updates.r33.ca/addons/catalog.json
dotnet run tools/catalog.cs -- sign out/catalog.json
```

`build` runs the addons' own builds and never has the signing key. `sign` reads it from the `DAYBREAK_CATALOG_KEY` environment variable.
