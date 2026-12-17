// From AgctorSDK.Host, rebuild after changing utility classes in page templates or scripts:
// npx --yes tailwindcss@3.4.19 -c ../scripts/dashboard-tailwind.cjs -o wwwroot/css/dashboard-utilities.min.css --minify
module.exports = {
    darkMode: 'class',
    content: ['./Pages/**/*.cshtml', './ViewComponents/**/*.cs', './wwwroot/js/**/*.js']
};
