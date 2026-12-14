"""
Readable English product names for the demo catalog.

The Olist dataset has no product names (only a hashed id and a Portuguese category), so the catalog used to show
"Product 7c68e729". This module gives every product a plausible retail name, e.g. "Nordvale Cotton Bath Towel Set, Navy",
built from its category and price: a fictional brand, a kind of product that suits the price, and a descriptive word
and a variant that suit that kind.

The choice is a pure function of the product id (SHA-256), so it is stable across runs and machines, and it never draws
from the training RNG: costs, prices and every model input stay exactly the same. Names carry no information the model
uses. All brand names are invented.
"""
from __future__ import annotations

import hashlib
from collections import Counter
from typing import Iterable

BRANDS = [
    "Nordvale", "Brightwell", "Casora", "Veltra", "Lumora", "Ostrava", "Kestrel & Co", "Halden", "Marlow", "Sunbury",
    "Teravo", "Arbor Lane", "Quill & Pine", "Rovena", "Zentro", "Bellmont", "Corvel", "Elmstead", "Fairhaven", "Granit",
]

Kind = tuple[str, list[str], list[str]]   # (kind of product, descriptive words, variants)

COLOURS = ["Black", "White", "Grey", "Navy", "Red"]

FAMILIES: dict[str, list[Kind]] = {
    "bed_bath": [
        ("Bath Towel Set", ["Cotton", "Waffle-Weave", "Quick-Dry", "Organic Cotton"], ["White", "Navy", "Sage", "Set of 4"]),
        ("Duvet Cover Set", ["Percale", "Cotton", "Linen-Blend", "Jacquard"], ["Single", "Double", "King Size", "Queen Size"]),
        ("Fitted Sheet", ["Cotton", "Microfibre", "Jersey", "Percale"], ["Single", "Double", "King Size", "White"]),
        ("Pillowcase Pair", ["Cotton", "Satin", "Linen", "Bamboo"], ["White", "Grey", "Blush", "Standard"]),
        ("Bath Mat", ["Non-Slip", "Memory Foam", "Cotton", "Quick-Dry"], ["Grey", "White", "50 x 80 cm"]),
        ("Shower Curtain", ["Waterproof", "Mould-Resistant", "Printed"], ["180 x 200 cm", "White", "Botanical"]),
        ("Tablecloth", ["Stain-Resistant", "Linen", "Cotton", "Embroidered"], ["140 x 180 cm", "Round", "Sand", "White"]),
        ("Table Runner", ["Linen", "Jacquard", "Woven"], ["Sand", "Charcoal", "180 cm"]),
        ("Bedspread", ["Quilted", "Waffle-Weave", "Cotton"], ["Double", "King Size", "Ivory", "Charcoal"]),
    ],
    "beauty": [
        ("Moisturising Cream", ["Hydrating", "Nourishing", "Fragrance-Free", "Day"], ["50 ml", "100 ml"]),
        ("Facial Serum", ["Vitamin C", "Hyaluronic", "Retinol", "Brightening"], ["30 ml", "50 ml"]),
        ("Shampoo", ["Repair", "Volumising", "Anti-Dandruff", "Gentle"], ["250 ml", "400 ml", "1 L"]),
        ("Conditioner", ["Repair", "Smoothing", "Nourishing", "Colour-Protect"], ["250 ml", "400 ml"]),
        ("Body Lotion", ["Shea Butter", "Aloe Vera", "Hydrating", "Fragrance-Free"], ["200 ml", "400 ml"]),
        ("Hair Mask", ["Deep-Repair", "Argan Oil", "Keratin"], ["200 ml", "300 ml"]),
        ("Sunscreen", ["SPF 30", "SPF 50", "Sensitive", "Water-Resistant"], ["50 ml", "200 ml"]),
        ("Lip Balm", ["Moisturising", "Tinted", "SPF 15"], ["Twin Pack", "4.8 g"]),
        ("Hand Cream", ["Intensive", "Rose", "Unscented"], ["75 ml", "Travel Size"]),
        ("Electric Toothbrush", ["Sonic", "Rechargeable", "Whitening"], ["White", "Black", "Twin Pack"]),
    ],
    "perfume": [
        ("Eau de Parfum", ["Floral", "Woody", "Amber", "Citrus", "Oriental"], ["50 ml", "100 ml"]),
        ("Eau de Toilette", ["Fresh", "Citrus", "Aquatic", "Musk"], ["50 ml", "100 ml"]),
        ("Body Mist", ["Vanilla", "Coconut", "Floral"], ["150 ml", "250 ml"]),
        ("Fragrance Gift Set", ["Floral", "Woody", "Classic"], ["For Her", "For Him"]),
    ],
    "sports": [
        ("Yoga Mat", ["Non-Slip", "Extra-Thick", "Eco"], ["Purple", "Blue", "6 mm"]),
        ("Dumbbell Set", ["Adjustable", "Neoprene", "Hex"], ["2 x 2 kg", "2 x 5 kg", "20 kg"]),
        ("Resistance Bands", ["Latex-Free", "Fabric", "Training"], ["Set of 3", "Set of 5"]),
        ("Football", ["Training", "Match", "All-Weather"], ["Size 4", "Size 5"]),
        ("Water Bottle", ["Insulated", "Leak-Proof", "Sports"], ["500 ml", "750 ml", "1 L"]),
        ("Cycling Gloves", ["Padded", "Breathable", "Fingerless"], ["Size M", "Size L"]),
        ("Skipping Rope", ["Speed", "Weighted", "Adjustable"], ["Black", "3 m"]),
        ("Gym Bag", ["Lightweight", "Water-Resistant", "Duffel"], ["Black", "Navy", "40 L"]),
        ("Swimming Goggles", ["Anti-Fog", "Mirrored", "Junior"], ["Black", "Blue"]),
        ("Camping Lantern", ["Rechargeable", "LED", "Collapsible"], ["Green", "300 Lumens"]),
    ],
    "computers": [
        ("Wireless Mouse", ["Ergonomic", "Silent", "Compact"], COLOURS[:3]),
        ("Mechanical Keyboard", ["Backlit", "Compact", "Wireless"], ["UK Layout", "Black", "Brown Switches"]),
        ("USB-C Hub", ["7-in-1", "Aluminium", "Slim"], ["Space Grey", "Silver"]),
        ("Laptop Stand", ["Adjustable", "Aluminium", "Foldable"], ["Silver", "Space Grey"]),
        ("External SSD", ["Portable", "High-Speed", "Rugged"], ["500 GB", "1 TB", "2 TB"]),
        ("Webcam", ["Full HD", "Wide-Angle", "Autofocus"], ["1080p", "Black"]),
        ("Mouse Pad", ["Extended", "Gel Wrist-Rest", "Non-Slip"], ["Black", "Grey", "90 x 40 cm"]),
        ("HDMI Cable", ["High-Speed", "Braided", "4K"], ["1 m", "2 m", "3 m"]),
        ("Laptop Sleeve", ["Padded", "Water-Resistant", "Slim"], ["13 in", "15.6 in", "Grey"]),
        ("Wi-Fi Adapter", ["Dual-Band", "USB 3.0", "Compact"], ["AC1200", "AX1800"]),
    ],
    "printing": [
        ("Graphics Tablet", ["Wireless", "Pen-Display", "Compact"], ["Small", "Medium", "10 in"]),
        ("Photo Printer", ["Wireless", "Compact", "Instant"], ["White", "Black"]),
        ("Ink Cartridge", ["High-Yield", "Original", "Compatible"], ["Black", "Colour", "Twin Pack"]),
        ("Tablet Case", ["Folio", "Shockproof", "Slim"], ["10 in", "11 in", "Black"]),
        ("Photo Paper", ["Glossy", "Matte", "Premium"], ["A4, 50 Sheets", "10 x 15 cm, 100 Sheets"]),
    ],
    "furniture": [
        ("Bookshelf", ["Oak", "Industrial", "Ladder"], ["White", "Natural", "5 Shelves"]),
        ("Side Table", ["Oak", "Marble-Top", "Round"], ["Natural", "Black", "45 cm"]),
        ("Wall Shelf", ["Floating", "Rustic", "Oak"], ["60 cm", "80 cm", "Set of 2"]),
        ("Coffee Table", ["Oak", "Glass-Top", "Rustic", "Scandinavian"], ["Natural", "Walnut", "100 cm"]),
        ("Picture Frame", ["Wooden", "Minimalist", "Gallery"], ["A4", "30 x 40 cm", "Set of 3"]),
        ("Wall Clock", ["Silent", "Minimalist", "Vintage"], ["30 cm", "40 cm", "Black"]),
        ("Floor Lamp", ["Arc", "Tripod", "Industrial"], ["Black", "Brass", "160 cm"]),
        ("Decorative Vase", ["Ceramic", "Glass", "Handmade"], ["Small", "Large", "Terracotta"]),
        ("Storage Basket", ["Seagrass", "Woven", "Cotton Rope"], ["Small", "Large", "Set of 3"]),
        ("Wall Mirror", ["Round", "Arched", "Bevelled"], ["50 cm", "80 cm", "Gold Frame"]),
    ],
    "seating": [
        ("Armchair", ["Upholstered", "Velvet", "Wingback"], ["Grey", "Green", "Beige"]),
        ("Sofa Cushion Set", ["Velvet", "Linen", "Textured"], ["Set of 2", "Set of 4", "Mustard"]),
        ("Footstool", ["Upholstered", "Velvet", "Storage"], ["Grey", "Pink", "Round"]),
        ("Mattress Topper", ["Memory Foam", "Microfibre", "Hypoallergenic"], ["Single", "Double", "King Size"]),
        ("Bed Frame", ["Solid Wood", "Upholstered", "Metal"], ["Double", "King Size", "Grey"]),
        ("Bedside Table", ["Oak", "Two-Drawer", "Modern"], ["White", "Natural", "Walnut"]),
        ("TV Unit", ["Oak", "Modern", "Low"], ["140 cm", "160 cm", "White"]),
        ("Garden Chair", ["Weatherproof", "Folding", "Acacia"], ["Set of 2", "Teak Finish", "Grey"]),
        ("Folding Table", ["Acacia", "Aluminium", "Bistro"], ["80 cm", "Round", "Natural"]),
    ],
    "office": [
        ("Office Chair", ["Ergonomic", "Mesh-Back", "Executive"], ["Black", "Grey"]),
        ("Standing Desk", ["Height-Adjustable", "Electric", "Compact"], ["120 cm", "140 cm", "Oak Top"]),
        ("Filing Cabinet", ["Lockable", "Steel", "Mobile"], ["3 Drawers", "White", "Grey"]),
        ("Desk Organiser", ["Bamboo", "Mesh", "Modular"], ["Black", "Natural"]),
        ("Monitor Riser", ["Wooden", "Adjustable", "Dual"], ["Natural", "Black"]),
    ],
    "housewares": [
        ("Frying Pan", ["Non-Stick", "Cast Iron", "Stainless Steel"], ["24 cm", "28 cm"]),
        ("Saucepan Set", ["Stainless Steel", "Non-Stick", "Induction"], ["Set of 3", "Set of 5"]),
        ("Food Storage Set", ["Glass", "Airtight", "Stackable"], ["Set of 5", "Set of 10"]),
        ("Chef's Knife", ["Damascus", "Stainless Steel", "Forged"], ["20 cm", "15 cm"]),
        ("Cutting Board", ["Bamboo", "Acacia", "Non-Slip"], ["Large", "Set of 3"]),
        ("Mixing Bowl Set", ["Stainless Steel", "Glass", "Nesting"], ["Set of 3", "Set of 5"]),
        ("Thermal Flask", ["Insulated", "Stainless Steel", "Leak-Proof"], ["500 ml", "1 L"]),
        ("Dinner Plate Set", ["Ceramic", "Stoneware", "Porcelain"], ["Set of 4", "Set of 6", "White"]),
        ("Coffee Mugs", ["Ceramic", "Stoneware", "Double-Wall"], ["Set of 4", "350 ml"]),
        ("Laundry Basket", ["Collapsible", "Woven", "Two-Section"], ["60 L", "Grey", "White"]),
    ],
    "phones": [
        ("Phone Case", ["Shockproof", "Slim", "Silicone", "Clear"], ["Black", "Clear", "Blue", "Pink"]),
        ("Screen Protector", ["Tempered-Glass", "Privacy", "Anti-Glare"], ["Pack of 2", "Pack of 3"]),
        ("Wireless Charger", ["Fast-Charge", "Magnetic", "3-in-1"], ["15 W", "White", "Black"]),
        ("Power Bank", ["Fast-Charge", "Slim", "Solar"], ["10,000 mAh", "20,000 mAh"]),
        ("Charging Cable", ["Braided", "Fast-Charge", "USB-C"], ["1 m", "2 m", "Twin Pack"]),
        ("Car Phone Holder", ["Magnetic", "Vent-Mount", "Dashboard"], ["Black", "Universal"]),
        ("Bluetooth Earbuds", ["True Wireless", "Noise-Cancelling", "Sport"], ["Black", "White"]),
        ("Smartphone", ["Dual-SIM", "5G", "Unlocked"], ["128 GB", "256 GB", "Midnight Black"]),
        ("Cordless Phone", ["DECT", "Hands-Free", "Twin"], ["Black", "Single", "Duo"]),
        ("Selfie Stick", ["Bluetooth", "Tripod", "Extendable"], ["Black", "White"]),
    ],
    "watches_gifts": [
        ("Analogue Watch", ["Classic", "Minimalist", "Stainless Steel"], ["40 mm", "Silver", "Brown Leather"]),
        ("Smartwatch", ["Fitness", "GPS", "AMOLED"], ["Black", "Silver", "44 mm"]),
        ("Chronograph Watch", ["Sport", "Water-Resistant", "Steel"], ["42 mm", "Black", "Blue Dial"]),
        ("Leather Wallet", ["RFID-Blocking", "Slim", "Bifold"], ["Brown", "Black"]),
        ("Jewellery Box", ["Velvet-Lined", "Wooden", "Travel"], ["Small", "Large", "Grey"]),
        ("Sunglasses", ["Polarised", "Aviator", "Retro"], ["Black", "Tortoiseshell", "Gold"]),
        ("Bracelet", ["Sterling Silver", "Leather", "Beaded"], ["Silver", "Gold", "Rose Gold"]),
    ],
    "gadgets": [
        ("LED Desk Lamp", ["Dimmable", "Foldable", "Wireless-Charging"], ["Black", "White"]),
        ("Novelty Mug", ["Colour-Changing", "Ceramic", "Retro"], ["350 ml", "Gift Box"]),
        ("Puzzle Cube", ["Speed", "Magnetic", "Classic"], ["3 x 3", "4 x 4"]),
        ("Mini Projector", ["Portable", "Full HD", "Wi-Fi"], ["White", "Grey"]),
        ("Star Projector", ["Galaxy", "Bluetooth", "Rotating"], ["Blue", "White"]),
        ("Instant Camera", ["Retro", "Compact", "Selfie"], ["Pastel Pink", "Mint", "Black"]),
        ("Board Game", ["Family", "Strategy", "Party"], ["2-6 Players", "Deluxe Edition"]),
        ("Gift Hamper", ["Gourmet", "Luxury", "Classic"], ["Small", "Large"]),
    ],
    "electronics": [
        ("Bluetooth Speaker", ["Waterproof", "Portable", "360-Degree"], ["Black", "Blue", "20 W"]),
        ("Over-Ear Headphones", ["Noise-Cancelling", "Wireless", "Studio"], ["Black", "Silver"]),
        ("Soundbar", ["Dolby Atmos", "Compact", "Wireless"], ["2.1 Channel", "Black"]),
        ("Action Camera", ["4K", "Waterproof", "Stabilised"], ["Black", "Bundle"]),
        ("Smart Plug", ["Wi-Fi", "Energy-Monitoring", "Mini"], ["Pack of 2", "Pack of 4"]),
        ("Security Camera", ["Outdoor", "Wi-Fi", "Night-Vision"], ["1080p", "2K", "White"]),
        ("Rechargeable Batteries", ["AA", "AAA", "High-Capacity"], ["Pack of 4", "Pack of 8"]),
        ("Extension Lead", ["Surge-Protected", "USB", "4-Way"], ["2 m", "5 m"]),
        ("Dash Cam", ["Full HD", "Front & Rear", "Wi-Fi"], ["1080p", "1440p"]),
    ],
    "toys": [
        ("Building Blocks", ["Classic", "Creative", "Junior"], ["500 Pieces", "1000 Pieces", "Age 4+"]),
        ("Plush Bear", ["Soft", "Classic", "Giant"], ["30 cm", "60 cm", "Brown"]),
        ("Remote Control Car", ["Off-Road", "High-Speed", "Stunt"], ["Red", "Blue", "Age 8+"]),
        ("Jigsaw Puzzle", ["Landscape", "Family", "Panoramic"], ["500 Pieces", "1000 Pieces"]),
        ("Dolls' House", ["Wooden", "Furnished", "Three-Storey"], ["Age 3+", "Pink"]),
        ("Toy Kitchen", ["Wooden", "Interactive", "Compact"], ["Age 3+", "White"]),
        ("Wooden Train Set", ["Classic", "Deluxe", "Starter"], ["50 Pieces", "Age 3+"]),
        ("Craft Kit", ["Bead", "Painting", "Slime"], ["Age 6+", "Age 8+"]),
        ("Action Figure", ["Poseable", "Collector's", "Superhero"], ["15 cm", "30 cm"]),
    ],
    "baby": [
        ("Baby Bottle", ["Anti-Colic", "Glass", "BPA-Free"], ["150 ml", "260 ml", "Pack of 2"]),
        ("Baby Monitor", ["Video", "Audio", "Wi-Fi"], ["White", "2.8 in Screen"]),
        ("Changing Mat", ["Waterproof", "Padded", "Foldable"], ["Grey", "White"]),
        ("Teething Ring", ["Silicone", "Cooling", "Natural Rubber"], ["Pack of 2", "Mint"]),
        ("Baby Blanket", ["Organic Cotton", "Knitted", "Muslin"], ["Grey", "Mint", "Pack of 2"]),
        ("Baby Carrier", ["Ergonomic", "Breathable", "4-Position"], ["Grey", "Navy"]),
        ("Nappies", ["Hypoallergenic", "Ultra-Dry", "Eco"], ["Size 3, 64 Pack", "Size 4, 52 Pack"]),
        ("Baby Wipes", ["Sensitive", "Water-Based", "Fragrance-Free"], ["Pack of 64", "12 x 64"]),
    ],
    "auto": [
        ("Car Seat Cover Set", ["Universal", "Waterproof", "Leatherette"], ["Black", "Grey", "Full Set"]),
        ("Car Vacuum Cleaner", ["Cordless", "Handheld", "Wet & Dry"], ["12 V", "Black"]),
        ("Jump Starter", ["Portable", "Lithium", "Heavy-Duty"], ["1000 A", "2000 A"]),
        ("Tyre Inflator", ["Digital", "Cordless", "Portable"], ["12 V", "Black"]),
        ("Car Floor Mats", ["Rubber", "All-Weather", "Universal"], ["Set of 4", "Black"]),
        ("Car Charger", ["Fast-Charge", "Dual-Port", "USB-C"], ["Black", "Twin Pack"]),
        ("Wiper Blades", ["Flat", "All-Season", "Silicone"], ["Front Pair", "24 in"]),
        ("Car Air Freshener", ["Vent", "Hanging", "Natural"], ["New Car", "Ocean", "Pack of 3"]),
    ],
    "stationery": [
        ("Notebook", ["Hardcover", "Dotted", "Spiral-Bound"], ["A5", "A4", "Black"]),
        ("Ballpoint Pens", ["Smooth-Writing", "Retractable", "Gel"], ["Pack of 10", "Blue", "Black"]),
        ("Weekly Planner", ["Undated", "Hardcover", "Academic"], ["A5", "2027 Edition"]),
        ("Highlighters", ["Pastel", "Chisel-Tip", "Fluorescent"], ["Pack of 6", "Pack of 12"]),
        ("Sketchbook", ["Heavyweight", "Spiral-Bound", "Mixed-Media"], ["A4", "A5"]),
        ("Pencil Case", ["Canvas", "Large-Capacity", "Zip"], ["Black", "Grey"]),
        ("Fountain Pen", ["Classic", "Steel-Nib", "Refillable"], ["Black", "Blue"]),
        ("Watercolour Paint Set", ["Artist", "Travel", "Student"], ["24 Colours", "36 Colours"]),
    ],
    "books_media": [
        ("Cookbook", ["Illustrated", "Bestselling", "Family"], ["Hardcover", "Paperback"]),
        ("Novel", ["Bestselling", "Award-Winning", "Classic"], ["Paperback", "Hardcover"]),
        ("Travel Guide", ["Illustrated", "Pocket", "Updated"], ["2026 Edition", "Paperback"]),
        ("Programming Handbook", ["Practical", "Complete", "Second Edition"], ["Paperback", "Hardcover"]),
        ("Music CD", ["Remastered", "Live", "Deluxe"], ["Single Disc", "Double Album"]),
        ("DVD Box Set", ["Complete", "Collector's", "Special"], ["Season 1", "Seasons 1-3"]),
        ("Children's Book", ["Illustrated", "Bedtime", "Activity"], ["Hardcover", "Board Book"]),
    ],
    "pets": [
        ("Dog Bed", ["Orthopaedic", "Washable", "Calming"], ["Medium", "Large", "Grey"]),
        ("Cat Scratching Post", ["Sisal", "Multi-Level", "Compact"], ["Grey", "Beige", "80 cm"]),
        ("Pet Bowl Set", ["Stainless Steel", "Non-Slip", "Raised"], ["Small", "Medium"]),
        ("Dog Lead", ["Reflective", "Retractable", "Padded"], ["5 m", "Medium", "Black"]),
        ("Cat Toy Set", ["Interactive", "Feather", "Catnip"], ["Pack of 5", "Pack of 10"]),
        ("Pet Carrier", ["Airline-Approved", "Soft-Sided", "Ventilated"], ["Small", "Medium"]),
        ("Grooming Brush", ["Self-Cleaning", "Deshedding", "Slicker"], ["Small", "Large"]),
        ("Dog Treats", ["Natural", "Grain-Free", "Dental"], ["200 g", "500 g"]),
    ],
    "garden": [
        ("Garden Hose", ["Expandable", "Kink-Free", "Reinforced"], ["15 m", "30 m"]),
        ("Pruning Shears", ["Bypass", "Ergonomic", "Ratchet"], ["20 cm", "Green"]),
        ("Plant Pot", ["Ceramic", "Self-Watering", "Terracotta"], ["Set of 3", "20 cm", "30 cm"]),
        ("Watering Can", ["Galvanised", "Indoor", "Long-Spout"], ["5 L", "10 L", "Green"]),
        ("Gardening Gloves", ["Thorn-Proof", "Breathable", "Leather"], ["Size M", "Size L"]),
        ("Lawn Sprinkler", ["Oscillating", "Rotating", "Adjustable"], ["Green", "300 m²"]),
        ("Solar Garden Lights", ["Warm White", "Weatherproof", "Stake"], ["Pack of 6", "Pack of 10"]),
        ("Hedge Trimmer", ["Cordless", "Electric", "Lightweight"], ["50 cm", "18 V"]),
        ("Compost Bin", ["Rotating", "Recycled", "Large"], ["220 L", "330 L"]),
    ],
    "fashion": [
        ("Leather Handbag", ["Genuine Leather", "Structured", "Classic"], ["Black", "Tan", "Burgundy"]),
        ("Backpack", ["Waterproof", "Laptop", "Rolltop"], ["Black", "Grey", "25 L"]),
        ("Crossbody Bag", ["Lightweight", "Leather", "Quilted"], ["Black", "Beige"]),
        ("Suitcase", ["Hard-Shell", "Spinner", "Cabin-Size"], ["55 cm", "68 cm", "Navy"]),
        ("Packing Cubes", ["Compression", "Lightweight", "Mesh"], ["Set of 4", "Set of 6", "Grey"]),
        ("Leather Belt", ["Genuine Leather", "Reversible", "Classic"], ["Brown", "Black", "Size M"]),
        ("Trainers", ["Running", "Lightweight", "Leather"], ["Size 41", "Size 42", "Size 43", "White"]),
        ("T-Shirt", ["Organic Cotton", "Slim-Fit", "Crew-Neck"], ["Size S", "Size M", "Size L", "Navy"]),
        ("Swimsuit", ["Quick-Dry", "Classic", "Sport"], ["Size S", "Size M", "Black"]),
    ],
    "games": [
        ("Wireless Controller", ["Ergonomic", "Pro", "Dual-Vibration"], ["Black", "White", "PC & Console"]),
        ("Gaming Headset", ["Surround-Sound", "Wireless", "Lightweight"], ["Black", "White"]),
        ("Charging Dock", ["Dual", "Fast-Charge", "LED"], ["Black", "White"]),
        ("Gaming Mouse", ["RGB", "Lightweight", "Wireless"], ["Black", "16,000 DPI"]),
        ("Racing Wheel", ["Force-Feedback", "Starter", "Pro"], ["With Pedals", "Black"]),
    ],
    "appliances": [
        ("Coffee Machine", ["Bean-to-Cup", "Filter", "Capsule"], ["Black", "Stainless Steel"]),
        ("Electric Kettle", ["Rapid-Boil", "Glass", "Temperature-Control"], ["1.7 L", "White", "Black"]),
        ("Blender", ["High-Speed", "Personal", "Glass Jug"], ["1.5 L", "600 W", "1000 W"]),
        ("Air Fryer", ["Digital", "Dual-Basket", "Compact"], ["4 L", "6 L", "9 L"]),
        ("Toaster", ["2-Slice", "4-Slice", "Long-Slot"], ["Stainless Steel", "Cream"]),
        ("Sandwich Maker", ["Non-Stick", "Deep-Fill", "3-in-1"], ["Black", "750 W"]),
        ("Steam Iron", ["Ceramic-Soleplate", "Anti-Drip", "Cordless"], ["2400 W", "Blue"]),
        ("Vacuum Cleaner", ["Cordless", "Bagless", "Pet Hair"], ["Grey", "Red"]),
        ("Pedestal Fan", ["Quiet", "Oscillating", "Remote-Control"], ["40 cm", "White", "Black"]),
    ],
    "music": [
        ("Acoustic Guitar", ["Beginner", "Dreadnought", "Classical"], ["Natural", "Size 4/4"]),
        ("Guitar Strings", ["Phosphor Bronze", "Nickel", "Coated"], ["Light Gauge", "Pack of 3"]),
        ("Digital Piano", ["Weighted-Key", "Portable", "Home"], ["88 Keys", "Black"]),
        ("Ukulele", ["Soprano", "Concert", "Mahogany"], ["Natural", "With Bag"]),
        ("Microphone", ["USB", "Condenser", "Dynamic"], ["Black", "With Stand"]),
        ("Music Stand", ["Folding", "Steel", "Orchestra"], ["Black"]),
    ],
    "tools": [
        ("Cordless Drill", ["Brushless", "Compact", "Combi"], ["18 V", "With 2 Batteries"]),
        ("Screwdriver Set", ["Precision", "Magnetic", "Insulated"], ["32 Pieces", "12 Pieces"]),
        ("Tape Measure", ["Magnetic", "Auto-Lock", "Heavy-Duty"], ["5 m", "8 m"]),
        ("Spirit Level", ["Aluminium", "Magnetic", "Digital"], ["60 cm", "120 cm"]),
        ("LED Work Light", ["Rechargeable", "Magnetic", "Folding"], ["2000 Lumens", "Yellow"]),
        ("Safety Goggles", ["Anti-Fog", "Over-Specs", "Impact-Resistant"], ["Clear", "Pack of 2"]),
        ("Toolbox", ["Steel", "Cantilever", "Rolling"], ["40 cm", "Red", "Black"]),
        ("Ceiling Light", ["Dimmable", "Flush", "Pendant"], ["Warm White", "Black", "40 cm"]),
        ("Smart Door Lock", ["Keyless", "Fingerprint", "Wi-Fi"], ["Black", "Satin Nickel"]),
    ],
    "food_drink": [
        ("Ground Coffee", ["Single-Origin", "Dark Roast", "Organic"], ["250 g", "500 g", "1 kg"]),
        ("Green Tea", ["Organic", "Jasmine", "Matcha"], ["50 Bags", "100 g"]),
        ("Olive Oil", ["Extra Virgin", "Cold-Pressed", "Organic"], ["500 ml", "750 ml", "1 L"]),
        ("Dark Chocolate", ["70% Cocoa", "Sea Salt", "Single-Origin"], ["100 g", "Pack of 5"]),
        ("Honey", ["Raw", "Wildflower", "Manuka"], ["250 g", "500 g"]),
        ("Granola", ["Crunchy", "Nut & Seed", "Low-Sugar"], ["500 g", "1 kg"]),
        ("Sparkling Water", ["Natural", "Lemon", "Mineral"], ["Pack of 6", "Pack of 12"]),
        ("Red Wine", ["Reserve", "Organic", "Malbec"], ["750 ml", "Case of 6"]),
        ("Spice Set", ["Gourmet", "World Cuisine", "Organic"], ["Set of 12", "Set of 20"]),
    ],
    "seasonal": [
        ("Artificial Christmas Tree", ["Pre-Lit", "Snow-Tipped", "Slim"], ["150 cm", "180 cm"]),
        ("Fairy Lights", ["Warm White", "Battery-Powered", "Outdoor"], ["100 LEDs", "10 m"]),
        ("Bauble Set", ["Glass", "Shatterproof", "Glitter"], ["Set of 12", "Red & Gold"]),
        ("Advent Calendar", ["Wooden", "Refillable", "Chocolate"], ["24 Days"]),
        ("Flower Bouquet", ["Seasonal", "Rose", "Mixed"], ["Classic", "Large"]),
        ("Artificial Plant", ["Potted", "Hanging", "Lifelike"], ["60 cm", "90 cm"]),
    ],
    "general": [
        ("Storage Box Set", ["Stackable", "Clear", "Lidded"], ["Set of 3", "Set of 6", "30 L"]),
        ("Multi-Tool", ["Stainless Steel", "Compact", "15-in-1"], ["Black", "Silver"]),
        ("Cleaning Kit", ["Multi-Surface", "Eco", "Professional"], ["8 Pieces", "12 Pieces"]),
        ("Packaging Tape", ["Heavy-Duty", "Clear", "Low-Noise"], ["Pack of 6", "48 mm x 66 m"]),
        ("Label Printer", ["Bluetooth", "Thermal", "Portable"], ["Black", "White"]),
        ("Display Stand", ["Acrylic", "Tiered", "Adjustable"], ["Clear", "Black"]),
        ("Shop Scale", ["Digital", "Waterproof", "Price-Computing"], ["30 kg", "40 kg"]),
        ("First Aid Kit", ["Compact", "Workplace", "Travel"], ["100 Pieces", "Red"]),
    ],
}

# Within each family, the kinds from typically cheapest to most expensive. A product's kind follows where its price lies
# in its category, so a charging cable is not the one that costs 290 and a smartphone not the one that costs 15.
KIND_PRICE_ORDER: dict[str, list[str]] = {
    "bed_bath": ["Bath Mat", "Pillowcase Pair", "Table Runner", "Fitted Sheet", "Shower Curtain", "Tablecloth",
                 "Bath Towel Set", "Bedspread", "Duvet Cover Set"],
    "beauty": ["Lip Balm", "Hand Cream", "Sunscreen", "Shampoo", "Conditioner", "Body Lotion", "Hair Mask",
               "Moisturising Cream", "Facial Serum", "Electric Toothbrush"],
    "perfume": ["Body Mist", "Eau de Toilette", "Eau de Parfum", "Fragrance Gift Set"],
    "sports": ["Skipping Rope", "Swimming Goggles", "Water Bottle", "Resistance Bands", "Cycling Gloves", "Football",
               "Yoga Mat", "Camping Lantern", "Gym Bag", "Dumbbell Set"],
    "computers": ["Mouse Pad", "HDMI Cable", "Wireless Mouse", "Laptop Sleeve", "Wi-Fi Adapter", "Laptop Stand",
                  "USB-C Hub", "Webcam", "Mechanical Keyboard", "External SSD"],
    "printing": ["Photo Paper", "Ink Cartridge", "Tablet Case", "Graphics Tablet", "Photo Printer"],
    "furniture": ["Picture Frame", "Storage Basket", "Decorative Vase", "Wall Clock", "Wall Shelf", "Wall Mirror",
                  "Side Table", "Floor Lamp", "Bookshelf", "Coffee Table"],
    "seating": ["Sofa Cushion Set", "Footstool", "Folding Table", "Garden Chair", "Bedside Table", "Mattress Topper",
                "TV Unit", "Armchair", "Bed Frame"],
    "office": ["Desk Organiser", "Monitor Riser", "Filing Cabinet", "Office Chair", "Standing Desk"],
    "housewares": ["Coffee Mugs", "Cutting Board", "Thermal Flask", "Laundry Basket", "Mixing Bowl Set",
                   "Food Storage Set", "Frying Pan", "Dinner Plate Set", "Chef's Knife", "Saucepan Set"],
    "phones": ["Screen Protector", "Charging Cable", "Phone Case", "Car Phone Holder", "Selfie Stick",
               "Wireless Charger", "Power Bank", "Bluetooth Earbuds", "Cordless Phone", "Smartphone"],
    "watches_gifts": ["Bracelet", "Leather Wallet", "Jewellery Box", "Sunglasses", "Analogue Watch", "Chronograph Watch",
                      "Smartwatch"],
    "gadgets": ["Novelty Mug", "Puzzle Cube", "LED Desk Lamp", "Star Projector", "Board Game", "Gift Hamper",
                "Instant Camera", "Mini Projector"],
    "electronics": ["Rechargeable Batteries", "Extension Lead", "Smart Plug", "Bluetooth Speaker", "Dash Cam",
                    "Security Camera", "Over-Ear Headphones", "Action Camera", "Soundbar"],
    "toys": ["Craft Kit", "Jigsaw Puzzle", "Action Figure", "Plush Bear", "Building Blocks", "Remote Control Car",
             "Wooden Train Set", "Toy Kitchen", "Dolls' House"],
    "baby": ["Teething Ring", "Baby Wipes", "Baby Bottle", "Nappies", "Changing Mat", "Baby Blanket", "Baby Carrier",
             "Baby Monitor"],
    "auto": ["Car Air Freshener", "Car Charger", "Wiper Blades", "Car Floor Mats", "Car Seat Cover Set", "Tyre Inflator",
             "Car Vacuum Cleaner", "Jump Starter"],
    "stationery": ["Highlighters", "Ballpoint Pens", "Pencil Case", "Notebook", "Sketchbook", "Weekly Planner",
                   "Watercolour Paint Set", "Fountain Pen"],
    "books_media": ["Children's Book", "Novel", "Music CD", "Travel Guide", "Cookbook", "Programming Handbook",
                    "DVD Box Set"],
    "pets": ["Cat Toy Set", "Dog Treats", "Pet Bowl Set", "Grooming Brush", "Dog Lead", "Pet Carrier",
             "Cat Scratching Post", "Dog Bed"],
    "garden": ["Gardening Gloves", "Plant Pot", "Pruning Shears", "Watering Can", "Solar Garden Lights",
               "Lawn Sprinkler", "Garden Hose", "Compost Bin", "Hedge Trimmer"],
    "fashion": ["T-Shirt", "Leather Belt", "Swimsuit", "Packing Cubes", "Crossbody Bag", "Backpack", "Trainers",
                "Leather Handbag", "Suitcase"],
    "games": ["Charging Dock", "Gaming Mouse", "Wireless Controller", "Gaming Headset", "Racing Wheel"],
    "appliances": ["Toaster", "Sandwich Maker", "Electric Kettle", "Steam Iron", "Pedestal Fan", "Blender", "Air Fryer",
                   "Vacuum Cleaner", "Coffee Machine"],
    "music": ["Guitar Strings", "Music Stand", "Microphone", "Ukulele", "Acoustic Guitar", "Digital Piano"],
    "tools": ["Safety Goggles", "Tape Measure", "Spirit Level", "Screwdriver Set", "LED Work Light", "Ceiling Light",
              "Toolbox", "Cordless Drill", "Smart Door Lock"],
    "food_drink": ["Sparkling Water", "Green Tea", "Dark Chocolate", "Granola", "Honey", "Ground Coffee", "Spice Set",
                   "Olive Oil", "Red Wine"],
    "seasonal": ["Bauble Set", "Fairy Lights", "Advent Calendar", "Flower Bouquet", "Artificial Plant",
                 "Artificial Christmas Tree"],
    "general": ["Packaging Tape", "First Aid Kit", "Cleaning Kit", "Multi-Tool", "Storage Box Set", "Display Stand",
                "Label Printer", "Shop Scale"],
}

for _family, _kinds in FAMILIES.items():
    _order = KIND_PRICE_ORDER[_family]
    assert sorted(_order) == sorted(k for k, _, _ in _kinds), f"KIND_PRICE_ORDER[{_family!r}] does not list its kinds"
    _kinds.sort(key=lambda kind: _order.index(kind[0]))

# Olist category (English, as in the catalog) -> family above. Unknown categories fall back to "general".
CATEGORY_FAMILY = {
    "bed_bath_table": "bed_bath",
    "health_beauty": "beauty", "diapers_and_hygiene": "baby",
    "perfumery": "perfume",
    "sports_leisure": "sports",
    "computers_accessories": "computers", "computers": "computers",
    "tablets_printing_image": "printing", "cine_photo": "electronics",
    "furniture_decor": "furniture", "home_confort": "furniture", "home_comfort_2": "furniture",
    "furniture_living_room": "seating", "furniture_bedroom": "seating", "furniture_mattress_and_upholstery": "seating",
    "kitchen_dining_laundry_garden_furniture": "seating",
    "office_furniture": "office",
    "housewares": "housewares",
    "telephony": "phones", "fixed_telephony": "phones",
    "watches_gifts": "watches_gifts",
    "cool_stuff": "gadgets",
    "electronics": "electronics", "audio": "electronics", "signaling_and_security": "electronics",
    "toys": "toys",
    "baby": "baby",
    "auto": "auto",
    "stationery": "stationery", "art": "stationery",
    "books_general_interest": "books_media", "books_technical": "books_media", "cds_dvds_musicals": "books_media",
    "pet_shop": "pets",
    "garden_tools": "garden", "costruction_tools_garden": "garden", "agro_industry_and_commerce": "garden",
    "flowers": "seasonal", "christmas_supplies": "seasonal",
    "fashion_bags_accessories": "fashion", "luggage_accessories": "fashion", "fashion_underwear_beach": "fashion",
    "fashion_shoes": "fashion", "fashion_male_clothing": "fashion",
    "consoles_games": "games",
    "small_appliances": "appliances", "home_appliances": "appliances", "home_appliances_2": "appliances",
    "small_appliances_home_oven_and_coffee": "appliances", "air_conditioning": "appliances",
    "musical_instruments": "music",
    "construction_tools_construction": "tools", "costruction_tools_tools": "tools", "construction_tools_lights": "tools",
    "construction_tools_safety": "tools", "home_construction": "tools",
    "food": "food_drink", "drinks": "food_drink", "food_drink": "food_drink",
    "market_place": "general", "industry_commerce_and_business": "general", "unknown": "general",
}


def _pick(options: list[str], digest: bytes, start: int) -> str:
    return options[int.from_bytes(digest[start:start + 2], "big") % len(options)]


def product_name(product_id: str, category: str, price_quantile: float | None = None) -> str:
    """
    A stable, readable name for one product: "<Brand> <Descriptor> <Kind>, <Variant>".

    price_quantile (0 = cheapest in its category, 1 = dearest) picks a kind of product that suits the
    price, give or take one step so neighbouring prices do not all get the same kind; without it the kind is arbitrary.
    """
    d = hashlib.sha256(product_id.encode("utf-8")).digest()
    kinds = FAMILIES[CATEGORY_FAMILY.get(category, "general")]
    if price_quantile is None:
        index = int.from_bytes(d[1:3], "big") % len(kinds)
    else:
        jitter = (-1, 0, 0, 0, 1)[d[7] % 5]
        index = min(len(kinds) - 1, max(0, int(price_quantile * len(kinds)) + jitter))
    kind, descriptors, variants = kinds[index]
    brand = BRANDS[d[0] % len(BRANDS)]
    descriptor = _pick(descriptors, d, 3)
    variant = _pick(variants, d, 5)
    if descriptor.lower() in kind.lower():   # "Leather Leather Belt" reads badly: drop the repeated word
        return f"{brand} {kind}, {variant}"
    return f"{brand} {descriptor} {kind}, {variant}"


def _price_quantiles(products: list[tuple]) -> dict[str, float | None]:
    """Where each product's price lies within its category: (rank - 0.5) / count, so 0 < q < 1. None without a price."""
    by_category: dict[str, list[tuple[float, str]]] = {}
    for pid, category, *rest in products:
        if rest and rest[0] is not None:
            by_category.setdefault(category, []).append((float(rest[0]), pid))
    quantiles: dict[str, float | None] = {pid: None for pid, *_ in products}
    for members in by_category.values():
        members.sort()
        for rank, (_, pid) in enumerate(members):
            quantiles[pid] = (rank + 0.5) / len(members)
    return quantiles


def catalog_names(products: Iterable[tuple]) -> dict[str, str]:
    """
    Names for a whole catalog of (product id, category) or (product id, category, price). With prices, each product's kind
    suits its price within its category. Names that would repeat get a model code from the product id, so every product
    in a list can be told apart; which product gets one does not depend on the order of the input.
    """
    items = sorted({(p[0], p[1], *p[2:3]) for p in products}, key=lambda p: p[0])
    quantiles = _price_quantiles(items)
    base = {pid: product_name(pid, category, quantiles[pid]) for pid, category, *_ in items}
    repeated = {name for name, count in Counter(base.values()).items() if count > 1}
    names = dict(base)
    length = 4
    while True:
        for pid, name in base.items():
            if name in repeated:
                names[pid] = f"{name} (Model {pid[:length].upper()})"
        clashes = {n for n, count in Counter(names.values()).items() if count > 1}
        if not clashes or length >= max(len(pid) for pid in base):
            return names
        repeated = {base[pid] for pid, n in names.items() if n in clashes}   # only the still-clashing ones get a longer code
        length *= 2
