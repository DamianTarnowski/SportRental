/** @type {import('tailwindcss').Config} */
module.exports = {
  content: [
    "./**/*.{razor,html,cs}",
    "../SportRental.Shared/**/*.{razor,html,cs}",
    "../SportRental.Admin/Components/**/*.{razor,html,cs}"
  ],
  theme: {
    extend: {},
  },
  plugins: [],
};
