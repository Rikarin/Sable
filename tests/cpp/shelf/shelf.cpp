#include "shelf.h"

#include <stdexcept>

namespace shelf {

static int books = 0;
static int shelves = 0;
int Shelf::made = 0;

int livingBooks() { return books; }
int shelvesAlive() { return shelves; }

Book::Book() : title_("untitled"), pages_(0) { ++books; }
Book::Book(const std::string &title, int pages) : title_(title), pages_(pages) { ++books; }
Book::Book(const Book &other) : title_(other.title_), pages_(other.pages_), colour_(other.colour_), chapters_(other.chapters_) { ++books; }
Book::~Book() { --books; }

std::string Book::title() const { return title_; }
double Book::weight() const { return pages_ * 2.0; }
double Book::weight(double perPage) const { return pages_ * perPage; }
double Book::weight(double perPage, double cover) const { return pages_ * perPage + cover; }

std::string Book::describe(int width) const {
    std::string text = title_;
    while (static_cast<int>(text.size()) < width) {
        text += '.';
    }
    return text;
}

std::string Book::describe(const std::string &prefix) const { return prefix + title_; }

int Book::wordsOn(int page) const {
    if (page < 1 || page > pages_) {
        throw std::out_of_range("no page " + std::to_string(page) + " in " + title_);
    }
    return page * 100;
}

std::vector<int> Book::chapterStarts() const { return chapters_; }
void Book::setChapterStarts(const std::vector<int> &starts) { chapters_ = starts; }

Book Book::thick(int pages) { return Book("thick", pages); }

void Counted::Release() const {
    if (--count_ == 0) {
        delete this;
    }
}

Shelf::Shelf(Size size) : size_(size) {
    ++shelves;
    ++made;
}

Shelf::~Shelf() { --shelves; }

void Shelf::add(const Book &book) { books_.push_back(book); }

const Book &Shelf::at(int index) const { return books_.at(static_cast<size_t>(index)); }

Book *Shelf::find(const std::string &title) {
    for (auto &book : books_) {
        if (book.title() == title) {
            return &book;
        }
    }
    return nullptr;
}

double Shelf::total(const std::vector<double> &weights) const {
    double sum = 0;
    for (double w : weights) {
        sum += w;
    }
    return sum;
}

void Shelf::fail(const char *why) const { throw 7; (void)why; }

} // namespace shelf
