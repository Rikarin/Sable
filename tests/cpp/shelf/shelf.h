// A small C++ library for `sable bindgen --cpp`'s tests (CppBindgenTests):
// classes, constructors and destructors, methods and overloads, enums,
// namespaces, std::string and std::vector, an exception, and a class
// counted as Jolt's are.
#pragma once

#include <string>
#include <vector>

namespace shelf {

enum class Colour : unsigned char { Red, Green = 5, Blue };

enum Size { Small = 1, Large = 3 };

/// Flags, as C++ has them: an enum with an operator|.
enum class Rows : unsigned { None = 0, Top = 1 << 0, Middle = 1 << 1, Bottom = 1 << 2 };

inline Rows operator|(Rows a, Rows b) { return static_cast<Rows>(static_cast<unsigned>(a) | static_cast<unsigned>(b)); }

/// The rows below 'row', together.
inline Rows below(Rows row) { return row == Rows::Top ? Rows::Middle | Rows::Bottom : row == Rows::Middle ? Rows::Bottom : Rows::None; }

/// How many Books are alive: what the tests see destructors by.
int livingBooks();

class Book {
public:
    Book();
    Book(const std::string &title, int pages);
    Book(const Book &other);
    ~Book();

    std::string title() const;
    int pages() const { return pages_; }
    void setPages(int pages) { pages_ = pages; }

    // Overloads: by type and by count, and a default.
    double weight() const;
    double weight(double perPage) const;
    double weight(double perPage, double cover) const;
    std::string describe(int width = 10) const;
    std::string describe(const std::string &prefix) const;

    Colour colour() const { return colour_; }
    void paint(Colour colour) { colour_ = colour; }

    /// Throws std::out_of_range when 'page' is not one of them.
    int wordsOn(int page) const;

    std::vector<int> chapterStarts() const;
    void setChapterStarts(const std::vector<int> &starts);

    static Book thick(int pages);

private:
    std::string title_;
    int pages_;
    Colour colour_ = Colour::Red;
    std::vector<int> chapters_;
};

namespace detail {
/// A namespace within one: still bound, by its name.
inline int answer() { return 42; }
} // namespace detail

/// Counted intrusively, as Jolt's RefTarget is.
class Counted {
public:
    void AddRef() const { ++count_; }
    void Release() const;
    virtual ~Counted() = default;
    int count() const { return count_; }

private:
    mutable int count_ = 0;
};

class Shelf : public Counted {
public:
    explicit Shelf(Size size);
    ~Shelf() override;

    void add(const Book &book);
    int count() const { return static_cast<int>(books_.size()); }
    const Book &at(int index) const;
    Book *find(const std::string &title);
    Size size() const { return size_; }
    double total(const std::vector<double> &weights) const;
    void fail(const char *why) const;

    static int made;

private:
    Size size_;
    std::vector<Book> books_;
};

int shelvesAlive();

} // namespace shelf
