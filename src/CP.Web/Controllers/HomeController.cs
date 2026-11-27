using System.Diagnostics;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CP.Web.Controllers;

/// <summary>
/// Panoramica. Per ora una pagina di benvenuto: i cruscotti dello staff e del partner arrivano con le fasi successive
/// del piano di migrazione (docs/piano-migrazione.md).
/// </summary>
public sealed class HomeController(UtenteCorrente utente) : AppController
{
    public IActionResult Index() => View(utente.IsPartner && !utente.IsStaff ? "IndexPartner" : "Index");

    [AllowAnonymous, ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error() => View(model: Activity.Current?.Id ?? HttpContext.TraceIdentifier);
}
