using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace IPRO.Entities;

// 822 (decision 97; the owner's staging try, 2026-12-30: an electrician answered "What services do you offer?" with one
// sentence and the draft named two services): the services a line of work usually offers, shown as boxes to tick on
// the screens that ask the question. A ticked box writes its line into the owner's own answer, so the rule "only what
// you list here is named on your pages" holds: the list is offered, the owner chooses. One entry per line of work in
// Professions.Offered (a test holds the two together), five to eight plain names each, no claim, no price.
public static class TypicalServices
{
    public const int Fewest = 5, Most = 8;

    public static readonly IReadOnlyDictionary<string, string[]> ByLineOfWork = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Accountant"] = new[] { "Personal tax returns", "Corporate tax returns", "Bookkeeping", "Financial statements", "Payroll", "GST/HST returns", "Tax planning", "Help with CRA letters" },
        ["Bookkeeper"] = new[] { "Monthly bookkeeping", "Catch-up bookkeeping", "Payroll", "GST/HST returns", "Accounts payable and receivable", "Bank reconciliations", "Year-end preparation", "Accounting software set-up" },
        ["Tax preparer"] = new[] { "Personal tax returns", "Self-employed tax returns", "Rental income returns", "Returns for seniors and students", "Late and past-year returns", "Changes to a filed return", "Help with CRA letters" },
        ["Payroll service"] = new[] { "Payroll processing", "Direct deposit", "Source deductions and remittances", "T4s and year-end", "Records of Employment", "New employee set-up", "Payroll reports" },
        ["Financial adviser"] = new[] { "Retirement planning", "Investment planning", "RRSPs and TFSAs", "Education savings (RESPs)", "Life insurance", "Estate planning", "Retirement income planning" },
        ["Financial planner"] = new[] { "Financial plans", "Retirement planning", "Cash flow and budgeting", "Education savings (RESPs)", "Tax planning", "Estate planning", "Insurance planning" },
        ["Insurance adviser"] = new[] { "Life insurance", "Critical illness insurance", "Disability insurance", "Health and dental plans", "Travel insurance", "Mortgage insurance", "Group benefits" },
        ["Insurance broker"] = new[] { "Home insurance", "Auto insurance", "Tenant and condo insurance", "Business insurance", "Liability insurance", "Life insurance", "Travel insurance" },
        ["Investment adviser"] = new[] { "Investment planning", "Portfolio management", "RRSPs and TFSAs", "Retirement income planning", "Education savings (RESPs)", "Portfolio reviews" },
        ["Group benefits adviser"] = new[] { "Group health and dental plans", "Group life and disability insurance", "Group retirement plans", "Health spending accounts", "Plan reviews and renewals", "Employee assistance programs" },
        ["Mortgage broker"] = new[] { "Home purchase mortgages", "Mortgage renewals", "Refinancing", "Pre-approvals", "First-time home buyers", "Mortgages for the self-employed", "Home equity lines of credit", "Rental property mortgages" },
        ["Mortgage agent"] = new[] { "Home purchase mortgages", "Pre-approvals", "Mortgage renewals", "Refinancing", "First-time home buyers", "Debt consolidation", "Home equity lines of credit" },
        ["Appliance repair"] = new[] { "Fridge and freezer repair", "Washer and dryer repair", "Dishwasher repair", "Oven and stove repair", "Microwave repair", "Appliance installation", "Maintenance visits" },
        ["Architect"] = new[] { "Custom home design", "Additions and renovations", "Commercial design", "Permit drawings", "Site and feasibility studies", "Interior layouts", "Construction review" },
        ["Auto repair shop"] = new[] { "Oil changes", "Brakes", "Tires and alignment", "Engine diagnostics", "Suspension and steering", "Air conditioning", "Safety inspections", "Seasonal tire changes" },
        ["Barber"] = new[] { "Haircuts", "Fades", "Beard trims", "Hot towel shaves", "Kids' cuts", "Seniors' cuts", "Line-ups" },
        ["Business consultant"] = new[] { "Business planning", "Strategy", "Operations reviews", "Financial analysis", "Marketing plans", "Coaching for owners", "Process improvement" },
        ["Carpenter"] = new[] { "Custom cabinetry", "Trim and mouldings", "Decks and fences", "Framing", "Doors and windows", "Built-in shelving", "Stairs and railings", "Repairs" },
        ["Carpet cleaner"] = new[] { "Carpet cleaning", "Upholstery cleaning", "Area rug cleaning", "Stain and odour removal", "Tile and grout cleaning", "Commercial carpet cleaning", "Move-out cleaning" },
        ["Caterer"] = new[] { "Weddings", "Corporate events", "Private parties", "Buffets", "Plated dinners", "Cocktail receptions", "Boxed lunches", "Dietary menus" },
        ["Chiropractor"] = new[] { "Chiropractic adjustments", "Back and neck pain", "Headaches", "Sports injuries", "Posture assessments", "Care after a car accident", "Custom orthotics" },
        ["Cleaning service"] = new[] { "House cleaning", "Deep cleaning", "Move-in and move-out cleaning", "Office cleaning", "Post-construction cleaning", "Window cleaning", "Regular scheduled visits" },
        ["Contractor"] = new[] { "Home renovations", "Kitchens", "Bathrooms", "Basements", "Additions", "Decks", "Repairs", "Commercial fit-ups" },
        ["Counsellor"] = new[] { "Individual counselling", "Couples counselling", "Family counselling", "Anxiety and stress", "Grief and loss", "Counselling for teens", "Online sessions" },
        ["Dentist"] = new[] { "Check-ups and cleanings", "Fillings", "Crowns and bridges", "Root canals", "Extractions", "Teeth whitening", "Dentures", "Emergency dental care" },
        ["Dietitian"] = new[] { "Nutrition assessments", "Meal planning", "Weight management", "Diabetes nutrition", "Digestive health", "Sports nutrition", "Online appointments" },
        ["Dog groomer"] = new[] { "Full grooms", "Bath and brush", "Nail trims", "Puppy grooms", "De-shedding", "Ear cleaning", "Teeth brushing" },
        ["Dog trainer"] = new[] { "Puppy classes", "Basic obedience", "Private lessons", "Behaviour consultations", "Leash walking", "Recall training", "Group classes" },
        ["Driving instructor"] = new[] { "Beginner driver courses", "In-car lessons", "Road test preparation", "Use of a car for the road test", "Refresher lessons", "Highway and night driving", "Winter driving" },
        ["Electrician"] = new[] { "Wiring and rewiring", "Panel upgrades", "Lighting installation", "Outlets and switches", "Troubleshooting and repairs", "EV charger installation", "Electrical inspections", "Commercial electrical work" },
        ["Engineer"] = new[] { "Structural design", "Building assessments", "Permit drawings", "Site inspections", "Engineering reports", "Renovation and addition design", "Project management" },
        ["Event planner"] = new[] { "Corporate events", "Weddings", "Private parties", "Conferences", "Venue and vendor booking", "Day-of coordination", "Event design" },
        ["Fitness trainer"] = new[] { "Personal training", "Small group training", "Strength training", "Weight loss programs", "Online coaching", "Fitness assessments", "Training for older adults" },
        ["Flooring installer"] = new[] { "Hardwood installation", "Laminate and vinyl plank", "Tile", "Carpet", "Floor refinishing", "Subfloor repair", "Stairs" },
        ["Florist"] = new[] { "Bouquets and arrangements", "Wedding flowers", "Sympathy flowers", "Event flowers", "Plants", "Flower delivery", "Flower subscriptions" },
        ["Funeral home"] = new[] { "Funeral services", "Cremation", "Memorial services", "Celebrations of life", "Pre-planning", "Burial arrangements", "Help with paperwork" },
        ["Graphic designer"] = new[] { "Logos", "Branding", "Brochures and print", "Social media graphics", "Packaging", "Signs and banners", "Presentations" },
        ["Hair salon"] = new[] { "Cuts and styling", "Colour", "Highlights and balayage", "Blowouts", "Treatments", "Updos and occasion hair", "Kids' cuts", "Extensions" },
        ["Handyman"] = new[] { "Small repairs", "Furniture assembly", "Drywall patching", "Painting touch-ups", "Shelves and mounting", "Door and lock repairs", "Caulking and sealing", "Odd jobs" },
        ["Heating and cooling"] = new[] { "Furnace repair", "Furnace installation", "Air conditioner repair", "Air conditioner installation", "Heat pumps", "Maintenance plans", "Water heaters", "Duct cleaning" },
        ["Home inspector"] = new[] { "Pre-purchase inspections", "Pre-listing inspections", "New home inspections", "Condo inspections", "Radon testing", "Thermal imaging", "Inspection reports" },
        ["Home stager"] = new[] { "Occupied home staging", "Vacant home staging", "Staging consultations", "Furniture rental", "Decluttering", "Redesign with what you own" },
        ["Immigration consultant"] = new[] { "Permanent residence applications", "Express Entry", "Family sponsorship", "Work permits", "Study permits", "Visitor visas", "Citizenship applications" },
        ["Interior designer"] = new[] { "Design consultations", "Room design", "Kitchen and bathroom design", "Space planning", "Colour and material selection", "Furniture selection", "Project coordination" },
        ["IT support"] = new[] { "Help desk support", "Network set-up", "Backups", "Security and antivirus", "Email and cloud set-up", "New computer set-up", "Repairs", "Managed IT for businesses" },
        ["Landscaper"] = new[] { "Lawn care", "Garden design", "Planting", "Patios and walkways", "Retaining walls", "Sod installation", "Spring and fall clean-ups", "Tree and shrub pruning" },
        ["Lawyer"] = new[] { "Real estate", "Wills and estates", "Family law", "Business law", "Employment law", "Civil litigation", "Powers of attorney" },
        ["Locksmith"] = new[] { "Lockouts", "Lock changes and rekeying", "Key cutting", "Car keys and fobs", "Deadbolt installation", "Commercial locks", "Safes" },
        ["Marketing consultant"] = new[] { "Marketing strategy", "Social media", "Search engine optimization", "Email marketing", "Online advertising", "Content writing", "Branding" },
        ["Massage therapist"] = new[] { "Relaxation massage", "Deep tissue massage", "Sports massage", "Prenatal massage", "Hot stone massage", "Cupping", "Direct billing" },
        ["Mover"] = new[] { "Local moves", "Long-distance moves", "Packing and unpacking", "Office moves", "Piano and heavy items", "Storage", "Loading and unloading" },
        ["Music teacher"] = new[] { "Piano lessons", "Guitar lessons", "Voice lessons", "Violin lessons", "Theory", "Exam preparation", "Online lessons", "Lessons for adults" },
        ["Notary"] = new[] { "Notarizing documents", "Certified true copies", "Affidavits and statutory declarations", "Travel consent letters", "Commissioning oaths", "Mobile notary visits" },
        ["Optometrist"] = new[] { "Eye exams", "Children's eye exams", "Contact lens fittings", "Glasses and frames", "Dry eye care", "Eye emergencies", "Laser surgery consultations" },
        ["Painter"] = new[] { "Interior painting", "Exterior painting", "Cabinet painting", "Deck and fence staining", "Drywall repair", "Wallpaper removal", "Commercial painting" },
        ["Paralegal"] = new[] { "Small claims court", "Landlord and tenant matters", "Traffic tickets", "Provincial offences", "Tribunal hearings", "Document preparation" },
        ["Pest control"] = new[] { "Ants", "Mice and rats", "Wasps and hornets", "Bed bugs", "Cockroaches", "Wildlife removal", "Prevention plans", "Commercial pest control" },
        ["Photographer"] = new[] { "Portraits", "Family photos", "Weddings", "Events", "Headshots", "Real estate photography", "Product photography", "Newborn photos" },
        ["Physiotherapist"] = new[] { "Assessments", "Sports injuries", "Back and neck pain", "Rehabilitation after surgery", "Motor vehicle accident rehabilitation", "Pelvic health", "Acupuncture", "Exercise programs" },
        ["Plumber"] = new[] { "Leak repairs", "Drain cleaning", "Water heaters", "Toilets and faucets", "Pipe repair and replacement", "Sump pumps", "Bathroom and kitchen plumbing", "Emergency calls" },
        ["Property manager"] = new[] { "Tenant placement", "Rent collection", "Maintenance and repairs", "Property inspections", "Financial reporting", "Lease renewals", "Condo management" },
        ["Psychologist"] = new[] { "Psychological assessments", "Individual therapy", "Couples therapy", "Child and teen therapy", "Anxiety and depression", "Trauma", "Online sessions" },
        ["Real estate agent"] = new[] { "Buying a home", "Selling a home", "Home evaluations", "First-time buyers", "Investment properties", "Condos", "Relocation" },
        ["Renovator"] = new[] { "Kitchens", "Bathrooms", "Basements", "Additions", "Flooring", "Whole-home renovations", "Decks" },
        ["Roofer"] = new[] { "Roof replacement", "Roof repairs", "Shingles", "Flat roofs", "Metal roofing", "Eavestroughs", "Skylights", "Roof inspections" },
        ["Snow removal"] = new[] { "Driveway clearing", "Walkways and steps", "Parking lots", "Salting and sanding", "Seasonal contracts", "Per-visit clearing", "Roof snow removal" },
        ["Surveyor"] = new[] { "Boundary surveys", "Real property reports", "Topographic surveys", "Construction layout", "Subdivision surveys", "Building location certificates" },
        ["Translator"] = new[] { "Document translation", "Certified translations", "Website translation", "Legal translation", "Editing and proofreading", "Interpretation" },
        ["Travel agent"] = new[] { "Vacation packages", "Cruises", "Flights", "Group travel", "Destination weddings", "Travel insurance", "Custom itineraries" },
        ["Tutor"] = new[] { "Math", "English", "Science", "French", "Homework help", "Exam preparation", "Reading and writing", "Online tutoring" },
        ["Veterinarian"] = new[] { "Wellness exams", "Vaccinations", "Spay and neuter", "Dental care", "Surgery", "Emergency care", "X-rays and lab tests", "Microchipping" },
        ["Videographer"] = new[] { "Wedding videos", "Corporate videos", "Event coverage", "Promotional videos", "Social media videos", "Drone footage", "Editing" },
        ["Web designer"] = new[] { "Website design", "Website redesign", "Online stores", "Website maintenance", "Search engine optimization", "Hosting", "Logo and branding" },
        ["Wedding planner"] = new[] { "Full planning", "Partial planning", "Day-of coordination", "Venue and vendor selection", "Destination weddings", "Wedding design", "Budget planning" },
        ["Window cleaner"] = new[] { "Interior and exterior windows", "Screens and tracks", "Eavestrough cleaning", "Pressure washing", "Storefront windows", "High windows", "Skylights" },
        ["Yoga studio"] = new[] { "Beginner classes", "Hatha", "Vinyasa", "Yin", "Hot yoga", "Prenatal yoga", "Private sessions", "Workshops" },
    };

    // A line of work is often typed in its own words ("Plumbing and drain cleaning", "Residential electrical
    // contractor", seen on the first local look). The words a typed line of work is known by, as the start of a
    // word, in order: the first one found decides, so the narrower trade stands before the wider one ("window
    // clean" before "clean", "electric" before "contract", "lawn" before "law").
    public static readonly IReadOnlyList<(string Start, string LineOfWork)> Words = new (string, string)[]
    {
        ("window clean", "Window cleaner"),
        ("carpet clean", "Carpet cleaner"),
        ("dog groom", "Dog groomer"), ("pet groom", "Dog groomer"), ("groom", "Dog groomer"),
        ("dog train", "Dog trainer"),
        ("personal train", "Fitness trainer"), ("fitness", "Fitness trainer"),
        ("massage", "Massage therapist"),
        ("physio", "Physiotherapist"),
        ("chiro", "Chiropractor"),
        ("psycholog", "Psychologist"),
        ("counsel", "Counsellor"), ("psychotherap", "Counsellor"), ("therap", "Counsellor"),
        ("diet", "Dietitian"), ("nutrition", "Dietitian"),
        ("optom", "Optometrist"), ("eye care", "Optometrist"), ("eye exam", "Optometrist"),
        ("dent", "Dentist"),
        ("veterinar", "Veterinarian"), ("vet clinic", "Veterinarian"), ("animal hospital", "Veterinarian"),
        ("yoga", "Yoga studio"), ("pilates", "Yoga studio"),
        ("barber", "Barber"),
        ("hair", "Hair salon"),
        ("electric", "Electrician"),
        ("plumb", "Plumber"), ("drain", "Plumber"),
        ("hvac", "Heating and cooling"), ("heating", "Heating and cooling"), ("furnace", "Heating and cooling"), ("air condition", "Heating and cooling"), ("cooling", "Heating and cooling"),
        ("roof", "Roofer"),
        ("paint", "Painter"),
        ("floor", "Flooring installer"),
        ("carpent", "Carpenter"), ("cabinet", "Carpenter"), ("woodwork", "Carpenter"),
        ("handyman", "Handyman"), ("handy", "Handyman"),
        ("landscap", "Landscaper"), ("lawn", "Landscaper"), ("garden", "Landscaper"),
        ("snow", "Snow removal"),
        ("pest", "Pest control"), ("exterminat", "Pest control"),
        ("locksmith", "Locksmith"), ("lock", "Locksmith"),
        ("appliance", "Appliance repair"),
        ("auto repair", "Auto repair shop"), ("auto service", "Auto repair shop"), ("automotive", "Auto repair shop"), ("mechanic", "Auto repair shop"), ("car repair", "Auto repair shop"),
        ("moving", "Mover"), ("mover", "Mover"),
        ("clean", "Cleaning service"), ("maid", "Cleaning service"), ("janitor", "Cleaning service"),
        ("home inspect", "Home inspector"), ("inspect", "Home inspector"),
        ("staging", "Home stager"), ("stager", "Home stager"),
        ("interior", "Interior designer"),
        ("architect", "Architect"),
        ("survey", "Surveyor"),
        ("engineer", "Engineer"),
        ("renovat", "Renovator"), ("remodel", "Renovator"),
        ("construct", "Contractor"), ("builder", "Contractor"), ("contract", "Contractor"),
        ("property manag", "Property manager"),
        ("real estate", "Real estate agent"), ("realtor", "Real estate agent"), ("realty", "Real estate agent"),
        ("mortgage", "Mortgage broker"),
        ("bookkeep", "Bookkeeper"),
        ("payroll", "Payroll service"),
        ("account", "Accountant"), ("cpa", "Accountant"),
        ("tax", "Tax preparer"),
        ("financial plan", "Financial planner"),
        ("invest", "Investment adviser"), ("wealth", "Investment adviser"),
        ("group benefit", "Group benefits adviser"), ("benefits", "Group benefits adviser"),
        ("insurance brok", "Insurance broker"),
        ("insurance", "Insurance adviser"),
        ("financial", "Financial adviser"),
        ("paralegal", "Paralegal"),
        ("notar", "Notary"),
        ("immigration", "Immigration consultant"),
        ("law", "Lawyer"), ("legal", "Lawyer"), ("attorney", "Lawyer"), ("solicitor", "Lawyer"),
        ("translat", "Translator"), ("interpret", "Translator"),
        ("travel", "Travel agent"),
        ("wedding", "Wedding planner"),
        ("event", "Event planner"),
        ("cater", "Caterer"),
        ("florist", "Florist"), ("flower", "Florist"),
        ("funeral", "Funeral home"),
        ("photo", "Photographer"),
        ("video", "Videographer"), ("film", "Videographer"),
        ("graphic", "Graphic designer"), ("logo", "Graphic designer"),
        ("web", "Web designer"),
        ("marketing", "Marketing consultant"), ("seo", "Marketing consultant"), ("social media", "Marketing consultant"),
        ("it support", "IT support"), ("it consult", "IT support"), ("it service", "IT support"), ("computer", "IT support"), ("tech support", "IT support"), ("managed it", "IT support"),
        ("tutor", "Tutor"),
        ("music", "Music teacher"), ("piano", "Music teacher"), ("guitar", "Music teacher"),
        ("driving", "Driving instructor"),
        ("consult", "Business consultant"), ("coach", "Business consultant"),
    };

    // The line of work a list is kept under, for what a person typed: its name, else the first of Words that starts
    // a word of it, else the longest listed name it holds whole. Null for a line of work nobody listed.
    public static string? LineOfWorkFor(string? typed)
    {
        var name = Professions.Clean(typed);
        if (name.Length == 0) return null;
        var exact = ByLineOfWork.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        var padded = " " + string.Join(" ", name.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " ";
        foreach (var word in Words)
            if (padded.Contains(" " + word.Start, StringComparison.Ordinal)) return word.LineOfWork;
        return ByLineOfWork.Keys.Where(k => padded.Contains(" " + k.ToLowerInvariant() + " ")).OrderByDescending(k => k.Length).FirstOrDefault();
    }

    public static IReadOnlyList<string> For(string? typed) =>
        LineOfWorkFor(typed) is { } name ? ByLineOfWork[name] : Array.Empty<string>();

    // What the question screens hand their script: every list under its line of work in lower case, and the words
    // in their order, each with the line of work it leads to.
    public static string Json() => JsonSerializer.Serialize(new
    {
        lists = ByLineOfWork.ToDictionary(p => p.Key.ToLowerInvariant(), p => p.Value),
        words = Words.Select(w => new[] { w.Start, w.LineOfWork.ToLowerInvariant() }).ToArray(),
    });
}
