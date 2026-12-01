# Third-party data notices / 第三方数据声明

The program is MIT-licensed. The bundled region catalog uses the following open data; their licenses apply to the corresponding data, not to the program.

- **Wikidata contributors — [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/).** [Wikidata copyright policy](https://www.wikidata.org/wiki/Wikidata:Copyright). Names and WGS84 representative points were obtained on 2026-12-01 from [Wikidata Query Service](https://query.wikidata.org/) using administrative identifiers P13971 or P442, point P625 and Chinese/English labels. Points are representative locations for weather requests, not legal boundaries.
- **GeoNames contributors — [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).** [Gazetteer license and format](https://download.geonames.org/export/dump/readme.txt). Adapted from the `CN.zip`, `HK.zip` and `MO.zip` extracts retrieved on 2026-12-01: Huai'an ([1807649](https://www.geonames.org/1807649/)), Hong Kong's 18 districts and Macao's eight locations. The derivative selects names and WGS84 points, adds Chinese labels, normalizes English labels to ASCII, and organizes data in this application's three-level hierarchy.

The catalog keeps the existing six-digit application IDs and parent paths so saved locations still resolve. Entries whose historical and current codes differ keep their historical ID and take the coordinates of the same named place, not of the present owner of the old code. Examples include Chongchuan (`320602` → `320613`), Haimen (`320684` → `320614`), Mengjin (`410306` → `410308`), Xisha (`460301` → `460302`), Nansha (`460302` → `460303`) and Da Qaidam (`632825` → `632857`). Direct-administered municipalities retain a repeated code at the city layer. Hong Kong and Macao keep the existing app IDs and do not claim those district IDs as current statutory codes.

应用代码采用 MIT。内嵌地区库基于 Wikidata（CC0 1.0）及 GeoNames（CC BY 4.0），保留原六位设置键及三级路径；部分历史代码对应的地名采用现行名称。坐标用于查询天气，表示地区代表点，不是行政边界。
