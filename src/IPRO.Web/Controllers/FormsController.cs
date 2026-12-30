using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class FormsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public FormsController(IPRODbContext db, IPackageEntitlementService entitlements)
    {
        _db = db;
        _entitlements = entitlements;
    }

    public async Task<IActionResult> Index()
    {
        var gate = await RequireFormAccessAsync();
        if (gate != null) return gate;

        var forms = await _db.WebsiteForms
            .Where(f => f.AgentUserId == AgentId)
            .OrderByDescending(f => f.UpdatedAt)
            .ToListAsync();
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);   // 639: the dates on the page
        return View(forms);
    }

    public async Task<IActionResult> Create()
    {
        var gate = await RequireFormAccessAsync();
        if (gate != null) return gate;

        return View(new FormBuilderViewModel
        {
            Fields = new List<FormFieldInput> { new() { FieldType = WebsiteFormFieldTypes.Text } }
        });
    }

    public async Task<IActionResult> Templates()
    {
        var gate = await RequireFormAccessAsync();
        if (gate != null) return gate;

        var agent = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == AgentId);
        var businessType = agent?.BusinessType ?? "All";
        // 816: an account with a starter pack is offered the pack's own form as well (its request form, to add again).
        var packType = agent == null ? businessType : await IPRO.DataAccess.StarterPacks.StarterTypeAsync(_db, agent);

        var templates = await _db.WebsiteStarterForms.AsNoTracking()
            .Where(f => f.IsActive && (f.BusinessType == businessType || f.BusinessType == packType || f.BusinessType == "All"))
            .OrderBy(f => f.BusinessType == "All" ? 1 : 0).ThenBy(f => f.SortOrder)
            .ToListAsync();
        var templateIds = templates.Select(t => t.Id).ToList();
        var fields = await _db.WebsiteStarterFormFields.AsNoTracking()
            .Where(f => templateIds.Contains(f.WebsiteStarterFormId))
            .OrderBy(f => f.SortOrder)
            .ToListAsync();

        ViewBag.FieldsByForm = fields.GroupBy(f => f.WebsiteStarterFormId).ToDictionary(g => g.Key, g => g.ToList());
        return View(templates);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AdoptTemplate(int starterFormId)
    {
        var gate = await RequireFormAccessAsync();
        if (gate != null) return gate;

        var agent = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == AgentId);
        var businessType = agent?.BusinessType ?? "All";
        var packType = agent == null ? businessType : await IPRO.DataAccess.StarterPacks.StarterTypeAsync(_db, agent);   // 816

        // Re-checks visibility server-side rather than trusting the id came from the gallery this
        // agent was actually shown -- defends against adopting a different vertical's template by
        // guessing an id.
        var template = await _db.WebsiteStarterForms.FirstOrDefaultAsync(f => f.Id == starterFormId
            && f.IsActive && (f.BusinessType == businessType || f.BusinessType == packType || f.BusinessType == "All"));
        if (template == null) return NotFound();

        var form = await IPRO.DataAccess.WebsiteFormTemplateCopier.CopyToAgentAsync(_db, template, AgentId);

        TempData["Success"] = $"Template adopted as '{form.Title}'. Use it as-is, or make changes below.";
        return RedirectToAction(nameof(Edit), new { id = form.Id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(FormBuilderViewModel model)
    {
        var gate = await RequireFormAccessAsync();
        if (gate != null) return gate;

        if (!ValidateBuilder(model))
        {
            return View(model);
        }

        var form = new WebsiteForm
        {
            AgentUserId = AgentId,
            Title = model.Title.Trim(),
            Description = model.Description.Trim(),
            SubmitButtonText = string.IsNullOrWhiteSpace(model.SubmitButtonText) ? "Submit" : model.SubmitButtonText.Trim(),
            SuccessMessage = string.IsNullOrWhiteSpace(model.SuccessMessage) ? "Thank you. Your response was sent." : model.SuccessMessage.Trim()
        };
        // 683 (audit 2026-11-26, W02-08): the form and its questions commit together. Each question was saved
        // on its own, so a failure half-way left a live form with some of its questions.
        await using (var saving = await _db.Database.BeginTransactionAsync())
        {
            _db.WebsiteForms.Add(form);
            await _db.SaveChangesAsync();

            await SaveFieldsAsync(form.Id, model);
            await saving.CommitAsync();
        }

        TempData["Success"] = "Form saved.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Preview(int id)
    {
        var gate = await RequireFormAccessAsync();
        if (gate != null) return gate;

        var formData = await IPRO.Web.Infrastructure.PublicFormBuilder.BuildForFormAsync(_db, id, AgentId);
        if (formData == null) return NotFound();

        var website = await _db.AgentWebsites.Include(w => w.AgentUser).FirstOrDefaultAsync(w => w.AgentUserId == AgentId);
        ViewBag.Website = website;
        ViewBag.Agent = website?.AgentUser ?? await _db.AgentUsers.FirstOrDefaultAsync(a => a.Id == AgentId);
        ViewBag.IsFormPreview = true;
        return View("~/Views/PublicWebsite/StandaloneForm.cshtml", formData);
    }

    public async Task<IActionResult> Edit(int id)
    {
        var gate = await RequireFormAccessAsync();
        if (gate != null) return gate;

        var form = await _db.WebsiteForms.FirstOrDefaultAsync(f => f.Id == id && f.AgentUserId == AgentId);
        if (form == null) return NotFound();

        var fields = await _db.WebsiteFormFields.Where(f => f.WebsiteFormId == id).OrderBy(f => f.SortOrder).ToListAsync();
        var fieldIds = fields.Select(f => f.Id).ToList();
        var options = await _db.WebsiteFormFieldOptions.Where(o => fieldIds.Contains(o.WebsiteFormFieldId)).OrderBy(o => o.SortOrder).ToListAsync();

        var model = new FormBuilderViewModel
        {
            Id = form.Id,
            Title = form.Title,
            Description = form.Description,
            SubmitButtonText = form.SubmitButtonText,
            SuccessMessage = form.SuccessMessage,
            Fields = fields.Select(f => new FormFieldInput
            {
                FieldType = f.FieldType,
                Label = f.Label,
                Placeholder = f.Placeholder,
                HelpText = f.HelpText,
                IsRequired = f.IsRequired,
                Options = options.Where(o => o.WebsiteFormFieldId == f.Id).Select(o => o.Text).ToList()
            }).ToList()
        };
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(FormBuilderViewModel model)
    {
        var gate = await RequireFormAccessAsync();
        if (gate != null) return gate;

        var form = await _db.WebsiteForms.FirstOrDefaultAsync(f => f.Id == model.Id && f.AgentUserId == AgentId);
        if (form == null) return NotFound();

        if (!ValidateBuilder(model))
        {
            return View(model);
        }

        form.Title = model.Title.Trim();
        form.Description = model.Description.Trim();
        form.SubmitButtonText = string.IsNullOrWhiteSpace(model.SubmitButtonText) ? "Submit" : model.SubmitButtonText.Trim();
        form.SuccessMessage = string.IsNullOrWhiteSpace(model.SuccessMessage) ? "Thank you. Your response was sent." : model.SuccessMessage.Trim();
        form.UpdatedAt = DateTime.UtcNow;

        // 683 (W02-08): the old questions go and the new ones arrive in one transaction. The delete was committed
        // first and each question then saved on its own: a failure, or a second press of Save, in between left the
        // live form with no questions, some of them, or each one twice.
        await using (var saving = await _db.Database.BeginTransactionAsync())
        {
            var existingFields = await _db.WebsiteFormFields.Where(f => f.WebsiteFormId == form.Id).ToListAsync();
            var existingFieldIds = existingFields.Select(f => f.Id).ToList();
            var existingOptions = await _db.WebsiteFormFieldOptions.Where(o => existingFieldIds.Contains(o.WebsiteFormFieldId)).ToListAsync();
            _db.WebsiteFormFieldOptions.RemoveRange(existingOptions);
            _db.WebsiteFormFields.RemoveRange(existingFields);
            await _db.SaveChangesAsync();

            await SaveFieldsAsync(form.Id, model);
            await saving.CommitAsync();
        }

        TempData["Success"] = "Form updated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var gate = await RequireFormAccessAsync();
        if (gate != null) return gate;

        var form = await _db.WebsiteForms.FirstOrDefaultAsync(f => f.Id == id && f.AgentUserId == AgentId);
        if (form == null) return NotFound();

        var fields = await _db.WebsiteFormFields.Where(f => f.WebsiteFormId == id).ToListAsync();
        var fieldIds = fields.Select(f => f.Id).ToList();
        var options = await _db.WebsiteFormFieldOptions.Where(o => fieldIds.Contains(o.WebsiteFormFieldId)).ToListAsync();

        // Website blocks pointing at this form (WebsiteFormSettings.WebsiteFormId) are left as-is -
        // PublicFormBuilder skips a block whose linked form no longer resolves, same as a deleted Poll.
        //
        // WebsiteFormSubmissionAnswers are DELIBERATELY not deleted here, and must not be added.
        // DOCS/17_FORMS.md promises the agent that submissions they already received survive a form
        // delete; WebsiteFormSubmissionAnswer snapshots FieldLabel/FieldType precisely so they can;
        // and WebsiteLeadsController.Details renders them off WebsiteLeadId, not off the form.
        // AgentDataEraser reaches them through the lead (fixed 2026-08-17 -- it used to reach them
        // through the form, which this method had just deleted, so they became unerasable). If you
        // came here to "clean up the orphans", the orphan was in the eraser and is already fixed.
        _db.WebsiteFormFieldOptions.RemoveRange(options);
        _db.WebsiteFormFields.RemoveRange(fields);
        _db.WebsiteForms.Remove(form);
        await _db.SaveChangesAsync();

        TempData["Success"] = "Form deleted.";
        return RedirectToAction(nameof(Index));
    }

    private async Task SaveFieldsAsync(int formId, FormBuilderViewModel model)
    {
        var sortOrder = 0;
        foreach (var fieldInput in model.Fields)
        {
            var fieldType = WebsiteFormFieldTypes.All.Contains(fieldInput.FieldType) ? fieldInput.FieldType : WebsiteFormFieldTypes.Text;
            var label = fieldInput.Label?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(label)) continue;

            var field = new WebsiteFormField
            {
                WebsiteFormId = formId,
                FieldType = fieldType,
                Label = label,
                Placeholder = fieldInput.Placeholder?.Trim() ?? string.Empty,
                HelpText = fieldInput.HelpText?.Trim() ?? string.Empty,
                IsRequired = fieldType == WebsiteFormFieldTypes.Section ? false : fieldInput.IsRequired,
                SortOrder = sortOrder++
            };
            _db.WebsiteFormFields.Add(field);
            await _db.SaveChangesAsync();

            if (!WebsiteFormFieldTypes.SupportsOptions(fieldType)) continue;

            var validOptions = (fieldInput.Options ?? new List<string>())
                .Select(o => o?.Trim() ?? string.Empty)
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .ToList();
            var optionOrder = 0;
            foreach (var optionText in validOptions)
            {
                _db.WebsiteFormFieldOptions.Add(new WebsiteFormFieldOption { WebsiteFormFieldId = field.Id, Text = optionText, SortOrder = optionOrder++ });
            }
            await _db.SaveChangesAsync();
        }
    }

    private bool ValidateBuilder(FormBuilderViewModel model)
    {
        model.Title = model.Title?.Trim() ?? string.Empty;
        model.Description = model.Description?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(model.Title))
        {
            ModelState.AddModelError(nameof(model.Title), "Form title is required.");
        }
        // 683 (audit 2026-11-26, W02-13): the columns are varchar(200/2000/100/500); a longer value failed the save
        // with an error page and every question typed was lost. Now the form comes back, as typed, with a message.
        if (model.Title.Length > 200)
        {
            ModelState.AddModelError(nameof(model.Title), "The form title can be at most 200 characters.");
        }
        if (model.Description.Length > 2000)
        {
            ModelState.AddModelError(nameof(model.Description), $"The description can be at most 2,000 characters (it has {model.Description.Length:N0}).");
        }
        if ((model.SubmitButtonText?.Trim().Length ?? 0) > 100)
        {
            ModelState.AddModelError(nameof(model.SubmitButtonText), "The button text can be at most 100 characters.");
        }
        if ((model.SuccessMessage?.Trim().Length ?? 0) > 500)
        {
            ModelState.AddModelError(nameof(model.SuccessMessage), "The thank-you message can be at most 500 characters.");
        }

        var fields = model.Fields ?? new List<FormFieldInput>();
        var nonSectionCount = 0;
        foreach (var field in fields)
        {
            var fieldType = WebsiteFormFieldTypes.All.Contains(field.FieldType) ? field.FieldType : WebsiteFormFieldTypes.Text;
            var label = field.Label?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(label)) continue;

            if (fieldType != WebsiteFormFieldTypes.Section) nonSectionCount++;

            if (WebsiteFormFieldTypes.SupportsOptions(fieldType))
            {
                var validOptionCount = (field.Options ?? new List<string>()).Count(o => !string.IsNullOrWhiteSpace(o));
                if (validOptionCount < 2)
                {
                    ModelState.AddModelError("", $"\"{label}\" needs at least 2 answer options.");
                }
            }
        }

        if (nonSectionCount == 0)
        {
            ModelState.AddModelError("", "Add at least one field (a section header alone isn't a usable form).");
        }

        return ModelState.IsValid;
    }

    private async Task<IActionResult?> RequireFormAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.CustomForms);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }
}
