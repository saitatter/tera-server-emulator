// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.DataCenter;

public sealed record ShopCatalogItem(
    int TemplateId,
    string Name,
    string ShopCategory,
    string RawCategory,
    string Source,
    int Amount,
    int Price,
    int RareGrade,
    string Icon,
    string Tooltip);
