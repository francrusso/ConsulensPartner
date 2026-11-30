using System.Diagnostics;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CP.Web.Controllers;

/// <summary>Panoramica dello staff; il partner va al suo portale.</summary>
public sealed class HomeController(UtenteCorrente utente) : AppController
{
    public IActionResult Index() => utente.IsPartner && !utente.IsStaff ? RedirectToAction("Index", "Portale") : View();

    [AllowAnonymous, ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error() => View(model: Activity.Current?.Id ?? HttpContext.TraceIdentifier);
}
