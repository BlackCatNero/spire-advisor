# Third-Party Notices (Modelib.SpireNet)

`Modelib.SpireNet` is a standalone Modelib adapter plugin & model package built on top of SpireNet and Modelib.

1. **Modelib (`python/modelib_client.py`)**
   - Upstream: https://github.com/iRyougi/Modelib
   - License: MIT
   - Included verbatim as `runner/modelib_client.py` (pure-stdlib TCP client for the `modelib/1` protocol).
   - `adapter/SpireNetAdapter.csproj` compiles against `Modelib.dll` (`IObservationAdapter` / `IObservationEncoder` public plugin interface) as a compile-time reference (`<Private>false</Private>`); `Modelib.dll` is never copied or redistributed.

2. **SpireNet (`../../mod/HostSrc/`, `../../server/spire/`, `../../vocab/`)**
   - Upstream: https://github.com/YuuLuo/spirenet
   - License: MIT
   - Compiled directly from this repository's shared fair-play encoder (`mod/HostSrc/`, Calc4) and pure-Python inference modules (`server/spire/`).
