// Standalone reader linked only with the pinned upstream Zano TESTNET
// libraries. Verify the committed bytes, not a new random coinbase.
#include "currency_core/currency_format_utils.h"
#include "currency_core/basic_pow_helpers.h"
#include "../release/fixtures/zano-pow-vectors.h"
#include <iostream>

int main()
{
    using namespace currency;
    using namespace epee::string_tools;
    std::cout << "TESTNET genesis " << epee::string_tools::pod_to_hex(get_genesis_hash()) << std::endl;
    for(const auto& v : zano_vectors)
    {
        blobdata bytes;
        block b{};
        if(!parse_hexstr_to_binbuff(std::string(v.block), bytes) ||
           !parse_and_validate_block_from_blob(bytes, b) || block_to_blob(b) != bytes ||
           get_block_height(b) != v.height || b.prev_id != crypto::cn_fast_hash("parent", 6) ||
           epee::string_tools::pod_to_hex(get_block_header_mining_hash(b)) != v.header ||
           epee::string_tools::pod_to_hex(get_block_hash(b)) != v.id)
            return 1;
        b.nonce = 0x0102030405060708ULL;
        if(epee::string_tools::pod_to_hex(get_block_hash(b)) != v.changedId ||
           epee::string_tools::pod_to_hex(get_block_header_mining_hash(b)) != v.header)
            return 2;
        std::cout << "Verified " << v.height << " with " << b.tx_hashes.size()
                  << " ordinary transaction hashes" << std::endl;
    }
}
