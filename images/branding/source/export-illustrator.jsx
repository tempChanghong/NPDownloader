#target illustrator
(function () {
    var root = new File($.fileName).parent.parent;
    var staging = new Folder(Folder.temp.fsName + "/NPDownloader-branding");
    var previousInteraction = app.userInteractionLevel;
    app.userInteractionLevel = UserInteractionLevel.DONTDISPLAYALERTS;
    try {
        var doc = app.open(new File(staging.fsName + "/master-sheet.svg"));
        var original = doc.artboards[0].artboardRect;
        var unit = (original[1] - original[3]) / 128;
        var names = ["Standard", "Small", "Dark mono", "Light mono"];
        var keys = ["standard", "small", "mono", "mono-light"];
        var standardSizes = [1024, 512, 256, 128, 96];
        var smallSizes = [256, 64, 48, 32, 24, 20, 16];
        var width = 128 * unit;
        for (var i = 0; i < names.length; i++) {
            var x = original[0] + i * 144 * unit;
            var rect = [x, original[1], x + width, original[3]];
            var board = i == 0 ? doc.artboards[0] : doc.artboards.add(rect);
            board.artboardRect = rect;
            board.name = names[i];
        }

        var gradientPaths = 0;
        for (var p = 0; p < doc.pathItems.length; p++) {
            if (doc.pathItems[p].fillColor.typename == "GradientColor") {
                if (doc.pathItems[p].fillColor.gradient.gradientStops.length != 5) {
                    throw Error("Expected five editable color stops");
                }
                gradientPaths++;
            }
        }
        if (doc.pathItems.length != 8 || gradientPaths != 4 ||
                doc.rasterItems.length || doc.placedItems.length) {
            throw Error("Unexpected objects in imported vector master");
        }

        for (var v = 0; v < keys.length; v++) {
            doc.artboards.setActiveArtboardIndex(v);
            var sizes = keys[v] == "standard" ? standardSizes : smallSizes;
            for (var j = 0; j < sizes.length; j++) {
                var size = sizes[j];
                var resolution = size <= 64 ? 4 * size : size;
                var png = new ExportOptionsPNG24();
                png.transparency = true;
                png.antiAliasing = true;
                png.artBoardClipping = true;
                png.horizontalScale = 100 * resolution / width;
                png.verticalScale = png.horizontalScale;
                doc.exportFile(new File(staging.fsName + "/" + keys[v] + "-" + size + ".png"), ExportType.PNG24, png);
            }
        }
        doc.artboards.setActiveArtboardIndex(0);
        app.executeMenuCommand("fitall");
        var options = new IllustratorSaveOptions();
        options.pdfCompatible = true;
        options.embedICCProfile = true;
        options.compressed = true;
        doc.saveAs(new File(root.fsName + "/npdownloader-logo.ai"), options);
        return "Illustrator " + app.version + ": " + doc.artboards.length + " artboards, " +
            doc.pathItems.length + " paths, " + gradientPaths + " editable gradient fills, 0 raster items";
    } finally {
        app.userInteractionLevel = previousInteraction;
    }
})();
